using FluentAssertions;
using IdempotencyEngine.Api.Controllers;
using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace IdempotencyEngine.Tests.Controllers;

public class IngestionControllerTests
{
    private class FakeIngestionService : IIngestionService
    {
        public IngestResult ResultToReturn { get; set; } = new(true, Guid.NewGuid(), 1);

        public Task<IngestResult> IngestBatchAsync(IngestBatchRequest request, CancellationToken ct = default)
        {
            return Task.FromResult(ResultToReturn);
        }
    }

    [Fact]
    public async Task IngestAsync_WhenSuccessful_ReturnsOkResult()
    {
        var controller = new IngestController(new FakeIngestionService());

        var request = new IngestBatchRequest("b1", "error", "default", "agent", null, "v1", new List<IngestSample> { new("e1", "err") });
        var actionResult = await controller.IngestAsync(request, CancellationToken.None);

        var ok = actionResult.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeOfType<IngestResult>();
    }

    [Fact]
    public async Task IngestSyncAsync_WhenSuccessful_ReturnsOkResult()
    {
        var controller = new IngestController(new FakeIngestionService());

        var request = new IngestBatchRequest("b3", "error", "default", "agent", null, "v1", new List<IngestSample> { new("e1", "err") });
        var actionResult = await controller.IngestSyncAsync(request, CancellationToken.None);

        var ok = actionResult.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeOfType<IngestResult>();
    }
}
