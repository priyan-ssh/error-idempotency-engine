using System.Data;
using Dapper;
using IdempotencyEngine.Domain.Constants;
using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Exceptions;
using IdempotencyEngine.Domain.Interfaces;
using Npgsql;

namespace IdempotencyEngine.Data.Services.Incident;

/// <summary>
/// Implements §8 conditional solution versioning using optimistic concurrency (no advisory lock).
/// </summary>
public class SolutionService : ISolutionService
{
    private readonly NpgsqlDataSource _dataSource;

    public SolutionService(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<RecordSolutionResponse> RecordSolutionAsync(
        Guid variantId,
        RecordSolutionRequest request,
        CancellationToken ct = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Text))
        {
            throw new DomainValidationException("Solution text cannot be null or whitespace.");
        }

        if (InputGuards.HasNul(request.Text) || InputGuards.HasNul(request.RecordedBy) || InputGuards.HasNul(request.Reason))
        {
            throw new DomainValidationException($"Text, recorded_by and reason {ValidationMessages.NulNotAllowed}");
        }

        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);

        try
        {
            var variantExists = await conn.ExecuteScalarAsync<bool>(
                new CommandDefinition(
                    "SELECT EXISTS(SELECT 1 FROM IncidentVariants WHERE id = @VariantId);",
                    new { VariantId = variantId },
                    transaction: tx,
                    commandTimeout: 5,
                    cancellationToken: ct)).ConfigureAwait(false);

            if (!variantExists)
            {
                await SafeRollbackAsync(tx).ConfigureAwait(false);
                throw new ResourceNotFoundException($"Variant '{variantId}' was not found.");
            }

            if (request.ExpectedSolutionId.HasValue)
            {
                const string supersedeSql = """
                    UPDATE VariantSolutions
                    SET superseded_at = now(),
                        superseded_reason = @Reason
                    WHERE variant_id = @VariantId
                      AND superseded_at IS NULL
                      AND id = @ExpectedSolutionId;
                    """;

                var rows = await conn.ExecuteAsync(
                    new CommandDefinition(
                        supersedeSql,
                        new
                        {
                            VariantId = variantId,
                            ExpectedSolutionId = request.ExpectedSolutionId.Value,
                            Reason = request.Reason
                        },
                        transaction: tx,
                        commandTimeout: 5,
                        cancellationToken: ct)).ConfigureAwait(false);

                if (rows == 0)
                {
                    var currentId = await GetCurrentSolutionIdAsync(conn, tx, variantId, ct).ConfigureAwait(false);
                    await SafeRollbackAsync(tx).ConfigureAwait(false);
                    throw new ConflictException(
                        "Expected solution does not match the current active solution. Re-fetch and retry.",
                        currentId);
                }
            }

            var newSolutionId = Guid.NewGuid();
            const string insertSql = """
                INSERT INTO VariantSolutions (id, variant_id, text, recorded_by, verified)
                VALUES (@Id, @VariantId, @Text, @RecordedBy, false);
                """;

            await conn.ExecuteAsync(
                new CommandDefinition(
                    insertSql,
                    new
                    {
                        Id = newSolutionId,
                        VariantId = variantId,
                        Text = request.Text,
                        RecordedBy = request.RecordedBy
                    },
                    transaction: tx,
                    commandTimeout: 5,
                    cancellationToken: ct)).ConfigureAwait(false);

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new RecordSolutionResponse(newSolutionId);
        }
        catch (PostgresException pgEx) when (pgEx.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await SafeRollbackAsync(tx).ConfigureAwait(false);
            var currentId = await GetCurrentSolutionIdFreshAsync(variantId, ct).ConfigureAwait(false);
            throw new ConflictException(
                "A current solution already exists for this variant. Re-fetch and retry.",
                currentId);
        }
        catch (PostgresException pgEx) when (pgEx.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            await SafeRollbackAsync(tx).ConfigureAwait(false);
            throw new ResourceNotFoundException($"Variant '{variantId}' was not found.");
        }
        catch (Exception ex) when (ex is not ConflictException && ex is not ResourceNotFoundException && ex is not DomainValidationException)
        {
            await SafeRollbackAsync(tx).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<Guid?> GetCurrentSolutionIdAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid variantId,
        CancellationToken ct)
    {
        const string sql = """
            SELECT id
            FROM VariantSolutions
            WHERE variant_id = @VariantId AND superseded_at IS NULL;
            """;

        return await conn.QuerySingleOrDefaultAsync<Guid?>(
            new CommandDefinition(sql, new { VariantId = variantId }, transaction: tx, commandTimeout: 5, cancellationToken: ct)).ConfigureAwait(false);
    }

    private async Task<Guid?> GetCurrentSolutionIdFreshAsync(Guid variantId, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        const string sql = """
            SELECT id
            FROM VariantSolutions
            WHERE variant_id = @VariantId AND superseded_at IS NULL;
            """;

        return await conn.QuerySingleOrDefaultAsync<Guid?>(
            new CommandDefinition(sql, new { VariantId = variantId }, commandTimeout: 5, cancellationToken: ct)).ConfigureAwait(false);
    }

    private static async Task SafeRollbackAsync(NpgsqlTransaction tx)
    {
        try
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Disposal cleans up aborted transaction.
        }
    }
}
