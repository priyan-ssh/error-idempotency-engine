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

    [Range(1L, InputLimits.MaxCollapsedCount, ErrorMessage = ValidationMessages.CollapsedCountOutOfRange)]
    long CollapsedCount = 1
);
