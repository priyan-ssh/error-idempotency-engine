using System.ComponentModel.DataAnnotations;
using IdempotencyEngine.Domain.Constants;

namespace IdempotencyEngine.Domain.Dtos;

public record IngestSample(
    [Required(ErrorMessage = ValidationMessages.EventIdIsRequired)]
    [MaxLength(InputLimits.MaxEventIdLength, ErrorMessage = ValidationMessages.EventIdTooLong)]
    string EventId,

    [Required(ErrorMessage = ValidationMessages.RawTextIsRequired)]
    [StringLength(8192, MinimumLength = 1, ErrorMessage = ValidationMessages.RawTextLengthExceeded)]
    string RawText,

    IReadOnlyDictionary<string, object>? Context = null,

    [Range(1, long.MaxValue, ErrorMessage = ValidationMessages.CollapsedCountMustBeAtLeastOne)]
    long CollapsedCount = 1
);
