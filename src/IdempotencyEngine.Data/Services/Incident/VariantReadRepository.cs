using Dapper;
using IdempotencyEngine.Domain.Entities;
using IdempotencyEngine.Domain.Interfaces;
using Npgsql;

namespace IdempotencyEngine.Data.Services.Incident;

/// <summary>
/// Dapper repository for reading incident variants, fingerprint mappings, and solutions from PostgreSQL.
/// </summary>
public class VariantReadRepository : IVariantReadRepository
{
    private readonly NpgsqlDataSource _dataSource;

    public VariantReadRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<ExactLookupRow?> LookupExactMatchAsync(
        string kind,
        string domain,
        string shapeHash,
        string shapeVersion,
        string contextFingerprint,
        CancellationToken ct = default)
    {
        const string sql = """
            SELECT a.id AS AnchorId,
                   v.id AS VariantId,
                   COALESCE(v.verified, false) AS VariantVerified,
                   s.id AS SolutionId,
                   s.text AS SolutionText,
                   COALESCE(s.verified, false) AS SolutionVerified,
                   CASE WHEN vf.merged THEN vf.distance::real END AS MergedDistance
            FROM ProcessedIncidents a
            LEFT JOIN VariantFingerprints vf
              ON vf.incident_id = a.id
             AND vf.context_fingerprint = @Fingerprint
            LEFT JOIN IncidentVariants v
              ON v.id = vf.variant_id
            LEFT JOIN VariantSolutions s
              ON s.variant_id = v.id
             AND s.superseded_at IS NULL
            WHERE a.kind = @Kind
              AND a.domain = @Domain
              AND a.shape_hash = @ShapeHash
              AND a.shape_version = @ShapeVersion;
            """;

        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var cmd = new CommandDefinition(
            sql,
            new
            {
                Kind = kind,
                Domain = domain,
                ShapeHash = shapeHash,
                ShapeVersion = shapeVersion,
                Fingerprint = contextFingerprint
            },
            commandTimeout: 5,
            cancellationToken: ct);
        var row = await conn.QuerySingleOrDefaultAsync<ExactLookupQueryRow>(cmd).ConfigureAwait(false);
        return row is null
            ? null
            : new ExactLookupRow(
                row.AnchorId,
                row.VariantId,
                row.VariantVerified,
                row.SolutionId,
                row.SolutionText,
                row.SolutionVerified,
                row.MergedDistance);
    }

    public async Task<IReadOnlyDictionary<string, Guid>> GetVariantIdsByFingerprintsAsync(
        Guid incidentId,
        IEnumerable<string> fingerprints,
        CancellationToken cancellationToken = default)
    {
        var fpArray = fingerprints.Distinct(StringComparer.Ordinal).ToArray();
        if (fpArray.Length == 0)
        {
            return new Dictionary<string, Guid>(StringComparer.Ordinal);
        }

        const string sql = """
            SELECT context_fingerprint AS ContextFingerprint,
                   variant_id AS VariantId
            FROM VariantFingerprints
            WHERE incident_id = @IncidentId
              AND context_fingerprint = ANY(@Fingerprints);
            """;

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var cmd = new CommandDefinition(
            sql,
            new { IncidentId = incidentId, Fingerprints = fpArray },
            commandTimeout: 5,
            cancellationToken: cancellationToken);
        var rows = await conn.QueryAsync<(string ContextFingerprint, Guid VariantId)>(cmd).ConfigureAwait(false);

        var result = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            result[row.ContextFingerprint] = row.VariantId;
        }
        return result;
    }

    public async Task<VariantKNNResult?> FindNearestVariantAsync(Guid incidentId, float[] contextVector, string activeModel, CancellationToken ct = default)
    {
        // Exact search over this anchor's variants (few rows, found through idx_variants_incident). Ordering by the
        // global HNSW index instead would apply the anchor filter after the scan and could miss them all.
        const string sql = """
            WITH candidates AS MATERIALIZED (
                SELECT id, incident_id, (context_embedding <=> @Vector::vector) AS distance
                FROM IncidentVariants
                WHERE incident_id = @IncidentId
                  AND embedding_model = @ActiveModel
            )
            SELECT id AS VariantId, incident_id AS IncidentId, distance AS Distance
            FROM candidates
            ORDER BY distance ASC
            LIMIT 1;
            """;

        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var cmd = new CommandDefinition(
            sql,
            new { IncidentId = incidentId, Vector = contextVector, ActiveModel = activeModel },
            commandTimeout: 5,
            cancellationToken: ct);
        return await conn.QuerySingleOrDefaultAsync<VariantKNNResult>(cmd).ConfigureAwait(false);
    }

    public async Task<IncidentVariant?> GetVariantByFingerprintAsync(Guid incidentId, IEnumerable<string> contextFingerprint, CancellationToken cancellationToken = default)
    {
        var fp = contextFingerprint.FirstOrDefault();
        if (fp == null)
        {
            return null;
        }

        const string sql = """
            SELECT v.id AS Id,
                   v.incident_id AS IncidentId,
                   v.context_fingerprint AS ContextFingerprint,
                   v.embedding_model AS EmbeddingModel,
                   v.context_json::text AS ContextJson,
                   v.context_sample AS ContextSample,
                   v.status AS Status,
                   v.verified AS Verified,
                   v.merged_by_embedding AS MergedByEmbedding,
                   v.occurrence_count AS OccurrenceCount,
                   v.version AS Version,
                   v.first_seen_at AS FirstSeenAt,
                   v.last_seen_at AS LastSeenAt
            FROM VariantFingerprints vf
            JOIN IncidentVariants v ON v.id = vf.variant_id
            WHERE vf.incident_id = @IncidentId
              AND vf.context_fingerprint = @Fingerprint;
            """;

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var cmd = new CommandDefinition(
            sql,
            new { IncidentId = incidentId, Fingerprint = fp },
            commandTimeout: 5,
            cancellationToken: cancellationToken);
        var row = await conn.QuerySingleOrDefaultAsync<VariantRow>(cmd).ConfigureAwait(false);
        return row?.ToEntity();
    }

    public async Task<IncidentVariant?> GetVariantByIdAsync(Guid variantId, CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT id AS Id,
                   incident_id AS IncidentId,
                   context_fingerprint AS ContextFingerprint,
                   embedding_model AS EmbeddingModel,
                   context_json::text AS ContextJson,
                   context_sample AS ContextSample,
                   status AS Status,
                   verified AS Verified,
                   merged_by_embedding AS MergedByEmbedding,
                   occurrence_count AS OccurrenceCount,
                   version AS Version,
                   first_seen_at AS FirstSeenAt,
                   last_seen_at AS LastSeenAt
            FROM IncidentVariants
            WHERE id = @VariantId;
            """;

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var cmd = new CommandDefinition(sql, new { VariantId = variantId }, commandTimeout: 5, cancellationToken: cancellationToken);
        var row = await conn.QuerySingleOrDefaultAsync<VariantRow>(cmd).ConfigureAwait(false);
        return row?.ToEntity();
    }

    public async Task<VariantSolution?> GetActiveSolutionByVariantIdAsync(Guid variantId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT id AS Id,
                   variant_id AS VariantId,
                   text AS Text,
                   recorded_by AS RecordedBy,
                   verified AS Verified,
                   recorded_at AS RecordedAt,
                   superseded_at AS SupersededAt,
                   superseded_reason AS SupersededReason
            FROM VariantSolutions
            WHERE variant_id = @VariantId
              AND superseded_at IS NULL;
            """;

        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var cmd = new CommandDefinition(sql, new { VariantId = variantId }, commandTimeout: 5, cancellationToken: ct);
        var row = await conn.QuerySingleOrDefaultAsync<SolutionRow>(cmd).ConfigureAwait(false);
        return row?.ToEntity();
    }

    public async Task<IncidentVariant?> GetTopVariantForIncidentAsync(Guid incidentId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT id AS Id,
                   incident_id AS IncidentId,
                   context_fingerprint AS ContextFingerprint,
                   embedding_model AS EmbeddingModel,
                   context_json::text AS ContextJson,
                   context_sample AS ContextSample,
                   status AS Status,
                   verified AS Verified,
                   merged_by_embedding AS MergedByEmbedding,
                   occurrence_count AS OccurrenceCount,
                   version AS Version,
                   first_seen_at AS FirstSeenAt,
                   last_seen_at AS LastSeenAt
            FROM IncidentVariants
            WHERE incident_id = @IncidentId
            ORDER BY occurrence_count DESC, last_seen_at DESC
            LIMIT 1;
            """;

        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var cmd = new CommandDefinition(sql, new { IncidentId = incidentId }, commandTimeout: 5, cancellationToken: ct);
        var row = await conn.QuerySingleOrDefaultAsync<VariantRow>(cmd).ConfigureAwait(false);
        return row?.ToEntity();
    }

    private sealed class ExactLookupQueryRow
    {
        public Guid AnchorId { get; set; }
        public Guid? VariantId { get; set; }
        public bool VariantVerified { get; set; }
        public Guid? SolutionId { get; set; }
        public string? SolutionText { get; set; }
        public bool SolutionVerified { get; set; }
        public float? MergedDistance { get; set; }
    }

    private sealed class VariantRow
    {
        public Guid Id { get; set; }
        public Guid IncidentId { get; set; }
        public string ContextFingerprint { get; set; } = string.Empty;
        public string EmbeddingModel { get; set; } = string.Empty;
        public string ContextJson { get; set; } = "{}";
        public string ContextSample { get; set; } = "{}";
        public string Status { get; set; } = "active";
        public bool Verified { get; set; }
        public bool MergedByEmbedding { get; set; }
        public long OccurrenceCount { get; set; }
        public long Version { get; set; }
        public DateTime FirstSeenAt { get; set; }
        public DateTime LastSeenAt { get; set; }

        public IncidentVariant ToEntity() => new(
            Id,
            IncidentId,
            ContextFingerprint,
            Array.Empty<float>(),
            EmbeddingModel,
            ContextJson,
            ContextSample,
            Status,
            Verified,
            MergedByEmbedding,
            OccurrenceCount,
            Version,
            new DateTimeOffset(DateTime.SpecifyKind(FirstSeenAt, DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(LastSeenAt, DateTimeKind.Utc)));
    }

    private sealed class SolutionRow
    {
        public Guid Id { get; set; }
        public Guid VariantId { get; set; }
        public string Text { get; set; } = string.Empty;
        public string? RecordedBy { get; set; }
        public bool Verified { get; set; }
        public DateTime RecordedAt { get; set; }
        public DateTime? SupersededAt { get; set; }
        public string? SupersededReason { get; set; }

        public VariantSolution ToEntity() => new(
            Id,
            VariantId,
            Text,
            RecordedBy,
            Verified,
            new DateTimeOffset(DateTime.SpecifyKind(RecordedAt, DateTimeKind.Utc)),
            SupersededAt.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(SupersededAt.Value, DateTimeKind.Utc)) : null,
            SupersededReason);
    }
}
