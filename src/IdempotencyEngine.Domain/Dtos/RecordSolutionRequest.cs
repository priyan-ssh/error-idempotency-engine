using System.ComponentModel.DataAnnotations;
using IdempotencyEngine.Domain.Constants;

namespace IdempotencyEngine.Domain.Dtos;

public record RecordSolutionRequest(
    [Required(ErrorMessage = ValidationMessages.SolutionTextCannotBeNullOrWhitespace)]
    [MinLength(1, ErrorMessage = ValidationMessages.SolutionTextCannotBeNullOrWhitespace)]
    [MaxLength(InputLimits.MaxSolutionLength, ErrorMessage = ValidationMessages.SolutionTextTooLong)]
    string Text,

    [MaxLength(256, ErrorMessage = ValidationMessages.RecordedByTooLong)]
    string? RecordedBy = null,
    Guid? ExpectedSolutionId = null,
    [MaxLength(2048, ErrorMessage = ValidationMessages.ReasonTooLong)]
    string? Reason = null
);

public record RecordSolutionResponse(Guid SolutionId);
