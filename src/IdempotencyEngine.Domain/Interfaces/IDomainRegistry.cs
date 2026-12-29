using IdempotencyEngine.Domain.Entities;

namespace IdempotencyEngine.Domain.Interfaces;

/// <summary>
/// Registry for reading and creating domains and retrieving per-domain configuration such as shape_version.
/// </summary>
public interface IDomainRegistry
{
    /// <summary>
    /// Retrieves a domain by name.
    /// </summary>
    Task<DomainItem?> GetDomainAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Lists all registered domains ordered by name.
    /// </summary>
    Task<IReadOnlyList<DomainItem>> ListDomainsAsync(CancellationToken ct = default);

    /// <summary>
    /// Creates a new domain in the registry.
    /// </summary>
    Task<DomainItem> CreateDomainAsync(string name, string? description, string shapeVersion = "v1", CancellationToken ct = default);
}
