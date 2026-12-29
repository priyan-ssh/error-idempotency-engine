using System.ComponentModel.DataAnnotations;
using IdempotencyEngine.Domain.Constants;

namespace IdempotencyEngine.Domain.Dtos;

public record LookupRequest(
    [AllowedValues("error", "problem", "decision", null, ErrorMessage = ValidationMessages.InvalidKind)]
    string? Kind = "error",

    [MaxLength(InputLimits.MaxDomainNameLength, ErrorMessage = ValidationMessages.InvalidDomainName)]
    string? Domain = "default",

    [Required(ErrorMessage = ValidationMessages.TextCannotBeNullOrWhitespace)]
    [MinLength(1, ErrorMessage = ValidationMessages.TextCannotBeNullOrWhitespace)]
    [MaxLength(InputLimits.MaxTextLength, ErrorMessage = ValidationMessages.LookupTextTooLong)]
    string Text = "",

    IReadOnlyDictionary<string, object>? Context = null
);
