using Dapper;
using IdempotencyEngine.Domain.Entities;
using IdempotencyEngine.Domain.Interfaces;
using Npgsql;

namespace IdempotencyEngine.Data.Services.Incident;

/// <summary>
/// Dapper repository for reading incident anchors from PostgreSQL.
/// </summary>
public class IncidentReadRepository : IIncidentReadRepository
{
    private readonly NpgsqlDataSource _dataSource;

    public IncidentReadRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<ProcessedIncident?> GetIncidentByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT id AS Id,
                   kind AS Kind,
                   domain AS Domain,
                   shape_hash AS ShapeHash,
                   shape_version AS ShapeVersion,
                   shape_template AS ShapeTemplate,
                   origin AS Origin,
                   embedding_model AS EmbeddingModel,
                   created_at AS CreatedAt,
                   updated_at AS UpdatedAt
            FROM ProcessedIncidents
            WHERE id = @Id;
            """;

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var cmd = new CommandDefinition(sql, new { Id = id }, commandTimeout: 5, cancellationToken: cancellationToken);
        var row = await conn.QuerySingleOrDefaultAsync<IncidentRow>(cmd).ConfigureAwait(false);
        return row?.ToEntity();
    }

    public async Task<ProcessedIncident?> GetIncidentByShapeAsync(string kind, string domain, string shapeHash, string shapeVersion, CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT id AS Id,
                   kind AS Kind,
                   domain AS Domain,
                   shape_hash AS ShapeHash,
                   shape_version AS ShapeVersion,
                   shape_template AS ShapeTemplate,
                   origin AS Origin,
                   embedding_model AS EmbeddingModel,
                   created_at AS CreatedAt,
                   updated_at AS UpdatedAt
            FROM ProcessedIncidents
            WHERE kind = @Kind
              AND domain = @Domain
              AND shape_hash = @ShapeHash
              AND shape_version = @ShapeVersion;
            """;

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var cmd = new CommandDefinition(
            sql,
            new { Kind = kind, Domain = domain, ShapeHash = shapeHash, ShapeVersion = shapeVersion },
            commandTimeout: 5,
            cancellationToken: cancellationToken);
        var row = await conn.QuerySingleOrDefaultAsync<IncidentRow>(cmd).ConfigureAwait(false);
        return row?.ToEntity();
    }

    public async Task<AnchorAnnResult?> FindNearestAnchorAsync(
        string kind,
        float[] errorVector,
        string activeModel,
        float threshold,
        CancellationToken ct = default)
    {
        const string sql = """
            SELECT id AS Id,
                   kind AS Kind,
                   domain AS Domain,
                   shape_hash AS ShapeHash,
                   shape_version AS ShapeVersion,
                   shape_template AS ShapeTemplate,
                   origin AS Origin,
                   embedding_model AS EmbeddingModel,
                   created_at AS CreatedAt,
                   updated_at AS UpdatedAt,
                   (error_embedding <=> @Vector::vector) AS Distance
            FROM ProcessedIncidents
            WHERE kind = @Kind
              AND embedding_model = @ActiveModel
              AND (error_embedding <=> @Vector::vector) <= @Threshold
            ORDER BY error_embedding <=> @Vector::vector ASC
            LIMIT 1;
            """;

        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var cmd = new CommandDefinition(
            sql,
            new { Kind = kind, Vector = errorVector, ActiveModel = activeModel, Threshold = (double)threshold },
            commandTimeout: 5,
            cancellationToken: ct);
        var row = await conn.QuerySingleOrDefaultAsync<IncidentAnnRow>(cmd).ConfigureAwait(false);
        return row is null ? null : new AnchorAnnResult(row.ToEntity(), row.Distance);
    }

    public async Task<IReadOnlyList<string>> GetValidDomainsAsync(CancellationToken cancellationToken = default)
    {
        const string sql = "SELECT name FROM Domains ORDER BY name ASC;";

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var cmd = new CommandDefinition(sql, commandTimeout: 5, cancellationToken: cancellationToken);
        var names = await conn.QueryAsync<string>(cmd).ConfigureAwait(false);
        return names.ToList();
    }

    private class IncidentRow
    {
        public Guid Id { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string Domain { get; set; } = string.Empty;
        public string ShapeHash { get; set; } = string.Empty;
        public string ShapeVersion { get; set; } = string.Empty;
        public string ShapeTemplate { get; set; } = string.Empty;
        public string? Origin { get; set; }
        public string EmbeddingModel { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        public ProcessedIncident ToEntity() => new(
            Id,
            Kind,
            Domain,
            ShapeHash,
            ShapeVersion,
            ShapeTemplate,
            Origin,
            Array.Empty<float>(),
            EmbeddingModel,
            new DateTimeOffset(DateTime.SpecifyKind(CreatedAt, DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(UpdatedAt, DateTimeKind.Utc)));
    }

    private sealed class IncidentAnnRow : IncidentRow
    {
        public double Distance { get; set; }
    }
}
