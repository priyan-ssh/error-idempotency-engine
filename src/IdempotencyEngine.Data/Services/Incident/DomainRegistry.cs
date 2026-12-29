using System.Text.RegularExpressions;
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
    private static readonly Regex ValidDomainNameRegex = new(
        @"^[a-z0-9][a-z0-9_-]{0,62}$",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(50));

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
        if (string.IsNullOrWhiteSpace(name) || !ValidDomainNameRegex.IsMatch(name))
        {
            throw new DomainValidationException(
                "Domain name must match ^[a-z0-9][a-z0-9_-]{0,62}$ (lowercase alphanumeric, hyphen, underscore, max 63 chars).");
        }

        if (InputGuards.HasNul(description) || InputGuards.HasNul(shapeVersion))
        {
            throw new DomainValidationException($"Description and shape_version {ValidationMessages.NulNotAllowed}");
        }

        var resolvedVersion = string.IsNullOrWhiteSpace(shapeVersion) ? "v1" : shapeVersion.Trim();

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
