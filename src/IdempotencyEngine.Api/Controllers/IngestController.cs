using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace IdempotencyEngine.Api.Controllers;

/// <summary>
/// Controller for ingesting error events and batches via HTTP.
/// </summary>
[ApiController]
[Route("ingest")]
[RequestSizeLimit(8 * 1024 * 1024)]
public class IngestController : ControllerBase
{
    private readonly IIngestionService _ingestionService;

    public IngestController(IIngestionService ingestionService)
    {
        _ingestionService = ingestionService ?? throw new ArgumentNullException(nameof(ingestionService));
    }

    /// <summary>
    /// Ingests a batch of events (spec POST /ingest). Returns 200 OK.
    /// </summary>
    [HttpPost]
    [ProducesResponseType(typeof(IngestResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<IngestResult>> IngestAsync([FromBody] IngestBatchRequest request, CancellationToken ct)
    {
        var result = await _ingestionService.IngestBatchAsync(request, ct).ConfigureAwait(false);
        return Ok(result);
    }

    /// <summary>
    /// Ingests a batch of events synchronously (spec POST /ingest/sync). Returns 200 OK.
    /// </summary>
    [HttpPost("sync")]
    [ProducesResponseType(typeof(IngestResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<IngestResult>> IngestSyncAsync([FromBody] IngestBatchRequest request, CancellationToken ct)
    {
        var result = await _ingestionService.IngestBatchAsync(request, ct).ConfigureAwait(false);
        return Ok(result);
    }
}
