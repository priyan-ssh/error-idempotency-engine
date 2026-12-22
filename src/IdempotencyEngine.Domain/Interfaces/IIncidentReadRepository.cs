using IdempotencyEngine.Domain.Entities;

namespace IdempotencyEngine.Domain.Interfaces;

public interface IIncidentReadRepository
{
    /// <summary>
    /// Retrieves an incident by its shape and version (independent of embedding model).
    /// </summary>
    Task<ProcessedIncident?> GetIncidentByShapeAsync(string kind, string domain, string shapeHash, string shapeVersion, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves an incident by id.
    /// </summary>
    Task<ProcessedIncident?> GetIncidentByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds the nearest incident anchor across domains within the same kind based on error vector, active model, and distance threshold.
    /// </summary>
    Task<AnchorAnnResult?> FindNearestAnchorAsync(
        string kind,
        float[] errorVector,
        string activeModel,
        float threshold,
        CancellationToken ct = default);

    /// <summary>
    /// Retrieves a list of all valid domain names from the registry.
    /// </summary>
    Task<IReadOnlyList<string>> GetValidDomainsAsync(CancellationToken cancellationToken = default);
}
