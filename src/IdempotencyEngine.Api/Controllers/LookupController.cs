using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace IdempotencyEngine.Api.Controllers;

/// <summary>
/// Controller for looking up error solutions across the 3-tier cascade (Exact -> Variant KNN -> Anchor ANN).
/// </summary>
[ApiController]
[Route("lookup")]
[RequestSizeLimit(256 * 1024)] // text and context are 8,192 characters each; JSON escaping can use 6 bytes per character
public class LookupController : ControllerBase
{
    private readonly ILookupService _lookupService;

    public LookupController(ILookupService lookupService)
    {
        _lookupService = lookupService ?? throw new ArgumentNullException(nameof(lookupService));
    }

    /// <summary>
    /// Looks up an error, problem, or decision solution using the 3-tier lookup cascade (POST /lookup).
    /// </summary>
    [HttpPost]
    [ProducesResponseType(typeof(LookupResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<LookupResult>> LookupAsync(
        [FromBody] LookupRequest request,
        CancellationToken ct = default)
    {
        var result = await _lookupService.LookupAsync(request, ct).ConfigureAwait(false);
        return Ok(result);
    }
}
