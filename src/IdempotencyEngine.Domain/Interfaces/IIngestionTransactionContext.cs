using IdempotencyEngine.Domain.Entities;

namespace IdempotencyEngine.Domain.Interfaces;

/// <summary>
/// Domain-level contract representing an active transactional context (Unit of Work)
/// during ingestion critical section execution. Decouples domain logic from database infrastructure.
/// </summary>
public interface IIngestionTransactionContext
{
    Task<bool> TryAcquireAdvisoryXactLockAsync(string lockKey, CancellationToken ct = default);

    Task<string?> TryClaimIngestEventAsync(string eventId, CancellationToken ct = default);

    Task IncrementVariantOccurrenceCountAsync(Guid variantId, long count, bool mergedByEmbedding, CancellationToken ct = default);

    Task<(Guid Id, bool IsNew)> InsertAnchorIfNotExistsAsync(ProcessedIncident incident, CancellationToken ct = default);

    Task<Guid?> RecheckVariantByFingerprintAsync(Guid incidentId, string fingerprint, CancellationToken ct = default);

    Task<VariantKNNResult?> FindNearestVariantKnnAsync(Guid incidentId, float[] contextEmbedding, string embeddingModel, CancellationToken ct = default);

    Task InsertVariantAsync(IncidentVariant variant, CancellationToken ct = default);

    Task InsertVariantFingerprintAsync(Guid incidentId, string contextFingerprint, Guid variantId, bool merged, double? distance, CancellationToken ct = default);

    Task NotifyAnchorCreatedAsync(Guid anchorId, CancellationToken ct = default);
}
