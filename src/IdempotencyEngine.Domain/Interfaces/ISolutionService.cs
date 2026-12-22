using IdempotencyEngine.Domain.Dtos;

namespace IdempotencyEngine.Domain.Interfaces;

/// <summary>
/// Service for recording versioned solutions with §8 optimistic concurrency.
/// </summary>
public interface ISolutionService
{
    Task<RecordSolutionResponse> RecordSolutionAsync(Guid variantId, RecordSolutionRequest request, CancellationToken ct = default);
}
