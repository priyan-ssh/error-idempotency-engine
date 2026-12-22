using System.ComponentModel.DataAnnotations;
using IdempotencyEngine.Domain.Constants;

namespace IdempotencyEngine.Domain.Dtos;

public record IngestBatchRequest(
    string? BatchId,

    [Required(ErrorMessage = ValidationMessages.KindIsRequired)]
    [AllowedValues("error", "problem", "decision", ErrorMessage = ValidationMessages.InvalidKind)]
    string? Kind,

    [Required(ErrorMessage = ValidationMessages.DomainIsRequired)]
    string? Domain,

    [Required(ErrorMessage = ValidationMessages.OriginIsRequired)]
    [AllowedValues("watcher", "agent", "human", "dashboard", ErrorMessage = ValidationMessages.InvalidOrigin)]
    string? Origin,

    string? RulesHash,
    string? ShapeVersion,

    [Required(ErrorMessage = ValidationMessages.SamplesCollectionCannotBeNull)]
    [MinLength(1, ErrorMessage = ValidationMessages.AtLeastOneSampleRequired)]
    [MaxLength(500, ErrorMessage = ValidationMessages.TooManySamples)]
    IReadOnlyList<IngestSample> Samples
);
