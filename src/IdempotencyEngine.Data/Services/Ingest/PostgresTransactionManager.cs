using System.Data;
using Dapper;
using IdempotencyEngine.Domain.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace IdempotencyEngine.Data.Services.Ingest;

/// <summary>
/// Implements database transaction management and post-commit notifications for ingestion.
/// Retries transient serialization (40001) and deadlock (40P01) failures up to 3 times.
/// </summary>
public class PostgresTransactionManager : ITransactionHelper
{
    private const int MaxTransientRetries = 3;
    private readonly NpgsqlDataSource _dataSource;
    private readonly ILogger<PostgresTransactionManager> _logger;

    public PostgresTransactionManager(NpgsqlDataSource dataSource, ILogger<PostgresTransactionManager>? logger = null)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _logger = logger ?? NullLogger<PostgresTransactionManager>.Instance;
    }

    public async Task<T> ExecuteInTransactionAsync<T>(
        Func<IIngestionTransactionContext, Task<T>> action,
        CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);

            try
            {
                var ctx = new PostgresIngestionContext(conn, tx);
                var result = await action(ctx).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return result;
            }
            catch (PostgresException pgEx) when (
                attempt < MaxTransientRetries &&
                (pgEx.SqlState == PostgresErrorCodes.DeadlockDetected ||
                 pgEx.SqlState == PostgresErrorCodes.SerializationFailure))
            {
                await SafeRollbackAsync(tx).ConfigureAwait(false);
                var delayMs = (10 * (attempt + 1)) + Random.Shared.Next(0, 15);
                _logger.LogWarning(
                    pgEx,
                    "Transient PostgreSQL error {SqlState} on transaction attempt {Attempt}/{MaxRetries}. Retrying in {DelayMs}ms.",
                    pgEx.SqlState,
                    attempt + 1,
                    MaxTransientRetries,
                    delayMs);
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await SafeRollbackAsync(tx).ConfigureAwait(false);
                _logger.LogError(ex, "Database transaction failed and was rolled back.");
                throw;
            }
        }
    }

    private async Task SafeRollbackAsync(NpgsqlTransaction tx)
    {
        try
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception rollbackEx)
        {
            _logger.LogWarning(rollbackEx, "Transaction rollback failed; connection disposal will clean up.");
        }
    }
}
