using IdempotencyEngine.Domain.Dtos;

namespace IdempotencyEngine.Domain.Interfaces;

/// <summary>
/// Provides lookup operations for error solutions and failure patterns across the 3-tier cascade.
/// </summary>
public interface ILookupService
{
    /// <summary>
    /// Executes the 3-tier lookup cascade (Exact -> Variant KNN -> Anchor ANN) for a lookup request.
    /// </summary>
    /// <param name="request">The lookup request containing kind, domain, text, and context.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The lookup result containing found status, anchor ID, variant ID, solution text, distance, and verification status.</returns>
    Task<LookupResult> LookupAsync(LookupRequest request, CancellationToken ct = default);
}
