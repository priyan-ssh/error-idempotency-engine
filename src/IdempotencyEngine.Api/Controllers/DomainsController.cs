using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Entities;
using IdempotencyEngine.Domain.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace IdempotencyEngine.Api.Controllers;

/// <summary>
/// Controller for listing and creating problem domains.
/// </summary>
[ApiController]
[Route("domains")]
public class DomainsController : ControllerBase
{
    private readonly IDomainRegistry _domainRegistry;

    public DomainsController(IDomainRegistry domainRegistry)
    {
        _domainRegistry = domainRegistry ?? throw new ArgumentNullException(nameof(domainRegistry));
    }

    /// <summary>
    /// Lists all registered domains (GET /domains).
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<DomainItem>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<DomainItem>>> ListAsync(CancellationToken ct)
    {
        var domains = await _domainRegistry.ListDomainsAsync(ct).ConfigureAwait(false);
        return Ok(domains);
    }

    /// <summary>
    /// Creates a new domain (POST /domains).
    /// </summary>
    [HttpPost]
    [RequestSizeLimit(64 * 1024)] // name, description (1,024 characters) and shape version
    [ProducesResponseType(typeof(DomainItem), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<DomainItem>> CreateAsync([FromBody] CreateDomainRequest request, CancellationToken ct)
    {
        var created = await _domainRegistry.CreateDomainAsync(
            request.Name,
            request.Description,
            request.ShapeVersion ?? "v1",
            ct).ConfigureAwait(false);

        return StatusCode(StatusCodes.Status201Created, created);
    }
}
