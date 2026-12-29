using Dapper;
using IdempotencyEngine.Domain.Entities;
using IdempotencyEngine.Domain.Interfaces;
using Npgsql;

namespace IdempotencyEngine.Data.Services.Ingest;

/// <summary>
/// Implements domain-level transaction context (Unit of Work) wrapping active Npgsql connection and transaction.
/// </summary>
public class PostgresIngestionContext : IIngestionTransactionContext
{
    private readonly NpgsqlConnection _conn;
    private readonly NpgsqlTransaction _tx;

    public PostgresIngestionContext(NpgsqlConnection conn, NpgsqlTransaction tx)
    {
        _conn = conn ?? throw new ArgumentNullException(nameof(conn));
        _tx = tx ?? throw new ArgumentNullException(nameof(tx));
    }

    public async Task<bool> TryAcquireAdvisoryXactLockAsync(string lockKey, CancellationToken ct)
    {
        const string sql = "SELECT pg_try_advisory_xact_lock(hashtextextended(@LockKey, 0));";
        var cmd = new CommandDefinition(sql, new { LockKey = lockKey }, transaction: _tx, commandTimeout: 5, cancellationToken: ct);
        return await _conn.QuerySingleAsync<bool>(cmd).ConfigureAwait(false);
    }

    public async Task<string?> TryClaimIngestEventAsync(string eventId, CancellationToken ct)
    {
        const string sql = @"
            INSERT INTO ProcessedIngests (event_id)
            VALUES (@EventId)
            ON CONFLICT (event_id) DO NOTHING
            RETURNING event_id;";

        var cmd = new CommandDefinition(sql, new { EventId = eventId }, transaction: _tx, commandTimeout: 5, cancellationToken: ct);
        return await _conn.QuerySingleOrDefaultAsync<string?>(cmd).ConfigureAwait(false);
    }

    public async Task IncrementVariantOccurrenceCountAsync(Guid variantId, long count, bool mergedByEmbedding, CancellationToken ct)
    {
        const string sql = @"
            UPDATE IncidentVariants
            SET occurrence_count = LEAST(occurrence_count::numeric + @Count, 9223372036854775807)::bigint,
                merged_by_embedding = merged_by_embedding OR @MergedByEmbedding,
                last_seen_at = NOW()
            WHERE id = @VariantId;";

        var cmd = new CommandDefinition(sql, new { VariantId = variantId, Count = count, MergedByEmbedding = mergedByEmbedding }, transaction: _tx, commandTimeout: 5, cancellationToken: ct);
        await _conn.ExecuteAsync(cmd).ConfigureAwait(false);
    }

    public async Task<(Guid Id, bool IsNew)> InsertAnchorIfNotExistsAsync(ProcessedIncident incident, CancellationToken ct)
    {
        const string insertSql = @"
            INSERT INTO ProcessedIncidents (id, kind, domain, shape_hash, shape_version, shape_template, origin, error_embedding, embedding_model, created_at, updated_at)
            VALUES (@Id, @Kind, @Domain, @ShapeHash, @ShapeVersion, @ShapeTemplate, @Origin, @ErrorEmbedding::vector, @EmbeddingModel, NOW(), NOW())
            ON CONFLICT (kind, domain, shape_hash, shape_version) DO NOTHING
            RETURNING id;";

        var cmd = new CommandDefinition(
            insertSql,
            new
            {
                incident.Id,
                incident.Kind,
                incident.Domain,
                incident.ShapeHash,
                incident.ShapeVersion,
                incident.ShapeTemplate,
                incident.Origin,
                incident.ErrorEmbedding,
                incident.EmbeddingModel
            },
            transaction: _tx,
            commandTimeout: 5,
            cancellationToken: ct);

        var returnedId = await _conn.QuerySingleOrDefaultAsync<Guid?>(cmd).ConfigureAwait(false);
        if (returnedId.HasValue && returnedId.Value != Guid.Empty)
        {
            return (returnedId.Value, true);
        }

        const string selectSql = @"
            SELECT id FROM ProcessedIncidents
            WHERE kind = @Kind AND domain = @Domain AND shape_hash = @ShapeHash AND shape_version = @ShapeVersion;";

        var selectCmd = new CommandDefinition(
            selectSql,
            new { incident.Kind, incident.Domain, incident.ShapeHash, incident.ShapeVersion },
            transaction: _tx,
            commandTimeout: 5,
            cancellationToken: ct);

        var existingId = await _conn.QuerySingleAsync<Guid>(selectCmd).ConfigureAwait(false);
        return (existingId, false);
    }

    public async Task<Guid?> RecheckVariantByFingerprintAsync(Guid incidentId, string fingerprint, CancellationToken ct)
    {
        const string sql = @"
            SELECT variant_id
            FROM VariantFingerprints
            WHERE incident_id = @IncidentId AND context_fingerprint = @Fingerprint;";

        var cmd = new CommandDefinition(sql, new { IncidentId = incidentId, Fingerprint = fingerprint }, transaction: _tx, commandTimeout: 5, cancellationToken: ct);
        return await _conn.QuerySingleOrDefaultAsync<Guid?>(cmd).ConfigureAwait(false);
    }

    public async Task<VariantKNNResult?> FindNearestVariantKnnAsync(Guid incidentId, float[] contextEmbedding, string embeddingModel, CancellationToken ct)
    {
        // Exact search over this anchor's variants; see VariantReadRepository.FindNearestVariantAsync.
        const string sql = @"
            WITH candidates AS MATERIALIZED (
                SELECT id, incident_id, (context_embedding <=> @Vector::vector) AS distance
                FROM IncidentVariants
                WHERE incident_id = @IncidentId AND embedding_model = @EmbeddingModel
            )
            SELECT id AS VariantId, incident_id AS IncidentId, distance AS Distance
            FROM candidates
            ORDER BY distance ASC
            LIMIT 1;";

        var cmd = new CommandDefinition(
            sql,
            new { IncidentId = incidentId, Vector = contextEmbedding, EmbeddingModel = embeddingModel },
            transaction: _tx,
            commandTimeout: 5,
            cancellationToken: ct);

        return await _conn.QuerySingleOrDefaultAsync<VariantKNNResult>(cmd).ConfigureAwait(false);
    }

    public async Task InsertVariantAsync(IncidentVariant variant, CancellationToken ct)
    {
        const string sql = @"
            INSERT INTO IncidentVariants (
                id, incident_id, context_fingerprint, context_embedding, embedding_model,
                context_json, context_sample, status, verified, merged_by_embedding,
                occurrence_count, version, first_seen_at, last_seen_at
            )
            VALUES (
                @Id, @IncidentId, @ContextFingerprint, @ContextEmbedding::vector, @EmbeddingModel,
                @ContextJson::jsonb, @ContextSample, @Status, @Verified, @MergedByEmbedding,
                @OccurrenceCount, @Version, @FirstSeenAt, @LastSeenAt
            );";

        var cmd = new CommandDefinition(
            sql,
            new
            {
                variant.Id,
                variant.IncidentId,
                variant.ContextFingerprint,
                variant.ContextEmbedding,
                variant.EmbeddingModel,
                variant.ContextJson,
                variant.ContextSample,
                variant.Status,
                variant.Verified,
                variant.MergedByEmbedding,
                variant.OccurrenceCount,
                variant.Version,
                variant.FirstSeenAt,
                variant.LastSeenAt
            },
            transaction: _tx,
            commandTimeout: 5,
            cancellationToken: ct);

        await _conn.ExecuteAsync(cmd).ConfigureAwait(false);
    }

    public async Task InsertVariantFingerprintAsync(
        Guid incidentId,
        string contextFingerprint,
        Guid variantId,
        bool merged,
        double? distance,
        CancellationToken ct)
    {
        const string sql = @"
            INSERT INTO VariantFingerprints (incident_id, context_fingerprint, variant_id, merged, distance)
            VALUES (@IncidentId, @ContextFingerprint, @VariantId, @Merged, @Distance)
            ON CONFLICT (incident_id, context_fingerprint) DO NOTHING;";

        var cmd = new CommandDefinition(
            sql,
            new
            {
                IncidentId = incidentId,
                ContextFingerprint = contextFingerprint,
                VariantId = variantId,
                Merged = merged,
                Distance = distance
            },
            transaction: _tx,
            commandTimeout: 5,
            cancellationToken: ct);

        await _conn.ExecuteAsync(cmd).ConfigureAwait(false);
    }

    public async Task NotifyAnchorCreatedAsync(Guid anchorId, CancellationToken ct)
    {
        const string sql = "SELECT pg_notify('anchor_created', @AnchorId);";
        var cmd = new CommandDefinition(
            sql,
            new { AnchorId = anchorId.ToString() },
            transaction: _tx,
            commandTimeout: 5,
            cancellationToken: ct);
        await _conn.ExecuteAsync(cmd).ConfigureAwait(false);
    }
}
