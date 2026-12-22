namespace IdempotencyEngine.Domain.Entities;

public record SolutionFailure(
    Guid Id,
    Guid VariantId,
    Guid? SolutionId,
    string? Note,
    string? RecordedBy,
    DateTimeOffset RecordedAt
);
