using System.ComponentModel.DataAnnotations;
using IdempotencyEngine.Domain.Constants;

namespace IdempotencyEngine.Domain.Dtos;

public record CreateDomainRequest(
    [Required(ErrorMessage = "Domain name is required.")]
    string Name,

    [MaxLength(1024, ErrorMessage = ValidationMessages.DescriptionTooLong)]
    string? Description = null,
    [MaxLength(32, ErrorMessage = ValidationMessages.ShapeVersionTooLong)]
    string? ShapeVersion = null
);
