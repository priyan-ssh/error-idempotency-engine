namespace IdempotencyEngine.Domain.Entities;

/// <summary>
/// Represents the result of an anchor-level ANN similarity search.
/// </summary>
public record AnchorAnnResult(
    ProcessedIncident Incident,
    double Distance
);
