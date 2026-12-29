using System.Text.Json.Serialization;

namespace IdempotencyEngine.Domain.Dtos;

/// <summary>
/// What happened to one sample. Outcome is hit, merged, new, needs_review, duplicate or failed;
/// Retryable and Reason are set only when Outcome is failed.
/// </summary>
public record IngestSampleResult(
    string EventId,
    Guid? AnchorId,
    Guid? VariantId,
    string Outcome,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Retryable = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null
);

/// <summary>
/// Result of one ingest batch. Success is true only when no sample failed. Duplicates count as stored.
/// </summary>
public record IngestResult(
    bool Success,
    Guid? IncidentId,
    int ProcessedCount,
    IReadOnlyList<IngestSampleResult>? Samples = null,
    string? Message = null,
    int StoredCount = 0,
    int FailedCount = 0
);
