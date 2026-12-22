using IdempotencyEngine.Domain.Entities;

namespace IdempotencyEngine.Domain.Interfaces;

public interface IVariantReadRepository
{
    /// <summary>
    /// Executes the single §5.8 Tier-1 lookup query joining ProcessedIncidents, VariantFingerprints, IncidentVariants, and active VariantSolutions.
    /// </summary>
    Task<ExactLookupRow?> LookupExactMatchAsync(
        string kind,
        string domain,
        string shapeHash,
        string shapeVersion,
        string contextFingerprint,
        CancellationToken ct = default);

    /// <summary>
    /// Retrieves a mapping of context fingerprint -> variant ID for all matching fingerprints under an anchor in a single query.
    /// </summary>
    Task<IReadOnlyDictionary<string, Guid>> GetVariantIdsByFingerprintsAsync(
        Guid incidentId,
        IEnumerable<string> fingerprints,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves an incident variant by its associated incident ID and context fingerprint.
    /// </summary>
    Task<IncidentVariant?> GetVariantByFingerprintAsync(
        Guid incidentId,
        IEnumerable<string> contextFingerprint,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves an incident variant by its unique variant ID.
    /// </summary>
    Task<IncidentVariant?> GetVariantByIdAsync(
        Guid variantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds the nearest incident variant based on the provided context vector and active model.
    /// </summary>
    Task<VariantKNNResult?> FindNearestVariantAsync(
        Guid incidentId,
        float[] contextVector,
        string activeModel,
        CancellationToken ct = default);

    /// <summary>
    /// Retrieves the active variant solution where superseded_at is null.
    /// </summary>
    Task<VariantSolution?> GetActiveSolutionByVariantIdAsync(Guid variantId, CancellationToken ct = default);

    /// <summary>
    /// Retrieves the top incident variant for an incident based on occurrence count and last seen time.
    /// </summary>
    Task<IncidentVariant?> GetTopVariantForIncidentAsync(Guid incidentId, CancellationToken ct = default);
}
