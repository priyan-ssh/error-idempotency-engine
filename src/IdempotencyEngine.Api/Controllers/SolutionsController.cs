using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace IdempotencyEngine.Api.Controllers;

/// <summary>
/// Controller for recording versioned solutions on incident variants.
/// </summary>
[ApiController]
[Route("variants")]
public class SolutionsController : ControllerBase
{
    private readonly ISolutionService _solutionService;

    public SolutionsController(ISolutionService solutionService)
    {
        _solutionService = solutionService ?? throw new ArgumentNullException(nameof(solutionService));
    }

    /// <summary>
    /// Records a solution for a variant with optional conditional supersede (POST /variants/{id}/solutions).
    /// </summary>
    [HttpPost("{id:guid}/solutions")]
    [RequestSizeLimit(1024 * 1024)] // solution text is at most 65,536 characters; JSON escaping can use 6 bytes per character
    [ProducesResponseType(typeof(RecordSolutionResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RecordSolutionResponse>> RecordSolutionAsync(
        Guid id,
        [FromBody] RecordSolutionRequest request,
        CancellationToken ct)
    {
        var response = await _solutionService.RecordSolutionAsync(id, request, ct).ConfigureAwait(false);
        return StatusCode(StatusCodes.Status201Created, response);
    }
}
