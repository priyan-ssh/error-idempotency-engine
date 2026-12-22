namespace IdempotencyEngine.Domain.Entities;

public record VariantSolution(
    Guid Id,
    Guid VariantId,
    string Text,
    string? RecordedBy,
    bool Verified,
    DateTimeOffset RecordedAt,
    DateTimeOffset? SupersededAt,
    string? SupersededReason
);
