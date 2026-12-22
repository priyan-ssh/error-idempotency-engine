namespace IdempotencyEngine.Domain.Entities;

/// <summary>
/// Result of the single Tier-1 lookup query (ProcessedIncidents LEFT JOIN VariantFingerprints LEFT JOIN IncidentVariants LEFT JOIN VariantSolutions).
/// </summary>
public record ExactLookupRow(
    Guid AnchorId,
    Guid? VariantId,
    bool VariantVerified,
    Guid? SolutionId,
    string? SolutionText,
    bool SolutionVerified,
    float? MergedDistance = null
);
