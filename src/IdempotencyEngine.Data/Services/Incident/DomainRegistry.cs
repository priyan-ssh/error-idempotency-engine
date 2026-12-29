using Dapper;
using IdempotencyEngine.Domain.Constants;
using IdempotencyEngine.Domain.Entities;
using IdempotencyEngine.Domain.Exceptions;
using IdempotencyEngine.Domain.Interfaces;
using Npgsql;

namespace IdempotencyEngine.Data.Services.Incident;

/// <summary>
/// Dapper-backed registry for reading and creating domains on a singleton NpgsqlDataSource.
/// </summary>
public class DomainRegistry : IDomainRegistry
{
    private readonly NpgsqlDataSource _dataSource;

    public DomainRegistry(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<DomainItem?> GetDomainAsync(string name, CancellationToken ct = default)
    {
        const string sql = """
            SELECT name AS Name,
                   description AS Description,
                   shape_version AS ShapeVersion,
                   created_at AS CreatedAt
            FROM Domains
            WHERE name = @Name;
            """;

        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var cmd = new CommandDefinition(sql, new { Name = name }, commandTimeout: 5, cancellationToken: ct);
        var row = await conn.QuerySingleOrDefaultAsync<DomainRow>(cmd).ConfigureAwait(false);
        return row?.ToEntity();
    }

    public async Task<IReadOnlyList<DomainItem>> ListDomainsAsync(CancellationToken ct = default)
    {
        const string sql = """
            SELECT name AS Name,
                   description AS Description,
                   shape_version AS ShapeVersion,
                   created_at AS CreatedAt
            FROM Domains
            ORDER BY name ASC;
            """;

        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var cmd = new CommandDefinition(sql, commandTimeout: 5, cancellationToken: ct);
        var rows = await conn.QueryAsync<DomainRow>(cmd).ConfigureAwait(false);
        return rows.Select(r => r.ToEntity()).ToList();
    }

    public async Task<DomainItem> CreateDomainAsync(string name, string? description, string shapeVersion = "v1", CancellationToken ct = default)
    {
        if (!InputGuards.IsValidDomainName(name))
        {
            throw new DomainValidationException(ValidationMessages.InvalidDomainName);
        }

        if (InputGuards.HasNul(description))
        {
            throw new DomainValidationException($"Description {ValidationMessages.NulNotAllowed}");
        }

        var resolvedVersion = string.IsNullOrWhiteSpace(shapeVersion) ? "v1" : shapeVersion;
        if (!InputGuards.IsValidShapeVersion(resolvedVersion))
        {
            throw new DomainValidationException(ValidationMessages.InvalidShapeVersion);
        }

        const string sql = """
            INSERT INTO Domains (name, description, shape_version)
            VALUES (@Name, @Description, @ShapeVersion)
            RETURNING name AS Name,
                      description AS Description,
                      shape_version AS ShapeVersion,
                      created_at AS CreatedAt;
            """;

        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var cmd = new CommandDefinition(
            sql,
            new { Name = name, Description = description, ShapeVersion = resolvedVersion },
            commandTimeout: 5,
            cancellationToken: ct);

        try
        {
            var row = await conn.QuerySingleAsync<DomainRow>(cmd).ConfigureAwait(false);
            return row.ToEntity();
        }
        catch (PostgresException pgEx) when (pgEx.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ConflictException($"Domain '{name}' already exists.");
        }
    }

    private sealed class DomainRow
    {
        public string Name { get; set; } = string.Empty;
        public string? Description { get; set; }
        public string ShapeVersion { get; set; } = "v1";
        public DateTime CreatedAt { get; set; }

        public DomainItem ToEntity() => new(
            Name,
            Description,
            ShapeVersion,
            new DateTimeOffset(DateTime.SpecifyKind(CreatedAt, DateTimeKind.Utc)));
    }
}
