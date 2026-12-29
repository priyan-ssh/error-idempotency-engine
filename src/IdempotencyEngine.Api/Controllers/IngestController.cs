using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace IdempotencyEngine.Api.Controllers;

/// <summary>
/// Controller for ingesting error events and batches via HTTP.
/// </summary>
/// <remarks>
/// The body always carries one result per sample. The status code tells the client whether to look closer:
/// 200 every sample stored (duplicates included), 207 some samples failed, 503 every sample failed and all can
/// be retried, 500 every sample failed and at least one cannot. Resending failed samples is safe: event ids
/// make an already-stored sample come back as "duplicate".
/// </remarks>
[ApiController]
[Route("ingest")]
[RequestSizeLimit(8 * 1024 * 1024)]
public class IngestController : ControllerBase
{
    private const int RetryAfterSeconds = 1;
    private readonly IIngestionService _ingestionService;

    public IngestController(IIngestionService ingestionService)
    {
        _ingestionService = ingestionService ?? throw new ArgumentNullException(nameof(ingestionService));
    }

    /// <summary>
    /// Ingests a batch of events (spec POST /ingest).
    /// </summary>
    [HttpPost]
    [ProducesResponseType(typeof(IngestResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(IngestResult), StatusCodes.Status207MultiStatus)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(IngestResult), StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType(typeof(IngestResult), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<IngestResult>> IngestAsync([FromBody] IngestBatchRequest request, CancellationToken ct)
    {
        var result = await _ingestionService.IngestBatchAsync(request, ct).ConfigureAwait(false);
        return ToResponse(result);
    }

    /// <summary>
    /// Ingests a batch of events synchronously (spec POST /ingest/sync). Same contract as POST /ingest.
    /// </summary>
    [HttpPost("sync")]
    [ProducesResponseType(typeof(IngestResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(IngestResult), StatusCodes.Status207MultiStatus)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(IngestResult), StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType(typeof(IngestResult), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<IngestResult>> IngestSyncAsync([FromBody] IngestBatchRequest request, CancellationToken ct)
    {
        var result = await _ingestionService.IngestBatchAsync(request, ct).ConfigureAwait(false);
        return ToResponse(result);
    }

    private ActionResult<IngestResult> ToResponse(IngestResult result)
    {
        if (result.FailedCount == 0)
        {
            return Ok(result);
        }

        if (result.StoredCount > 0)
        {
            return StatusCode(StatusCodes.Status207MultiStatus, result);
        }

        var allRetryable = result.Samples is not null && result.Samples.All(s => s.Retryable == true);
        if (allRetryable)
        {
            Response.Headers.RetryAfter = RetryAfterSeconds.ToString();
            return StatusCode(StatusCodes.Status503ServiceUnavailable, result);
        }

        return StatusCode(StatusCodes.Status500InternalServerError, result);
    }
}
