namespace IdempotencyEngine.Domain.Dtos;

public record LookupResult(
    bool Found,
    Guid? AnchorId,
    Guid? VariantId,
    Guid? SolutionId,
    string? Solution,
    float? Distance = null,
    bool Verified = false
);
