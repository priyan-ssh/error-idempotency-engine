namespace IdempotencyEngine.Domain.Dtos;

public record IngestSampleResult(
    string EventId,
    Guid? AnchorId,
    Guid? VariantId,
    string Outcome
);

public record IngestResult(
    bool Success,
    Guid? IncidentId,
    int ProcessedCount,
    IReadOnlyList<IngestSampleResult>? Samples = null,
    string? Message = null
);
