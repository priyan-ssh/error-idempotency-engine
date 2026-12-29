using FluentAssertions;
using IdempotencyEngine.Api.Controllers;
using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace IdempotencyEngine.Tests.Controllers;

public class LookupControllerTests
{
    private class FakeLookupService : ILookupService
    {
        public LookupResult ResultToReturn { get; set; } = new(true, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Solution text", null, true);

        public Task<LookupResult> LookupAsync(LookupRequest request, CancellationToken ct = default)
        {
            return Task.FromResult(ResultToReturn);
        }
    }

    [Fact]
    public async Task LookupAsync_WhenSuccessful_ReturnsOkResult()
    {
        var controller = new LookupController(new FakeLookupService());

        var actionResult = await controller.LookupAsync(new LookupRequest("error", "default", "some error text", null), CancellationToken.None);

        var ok = actionResult.Result.Should().BeOfType<OkObjectResult>().Subject;
        var result = ok.Value.Should().BeOfType<LookupResult>().Subject;
        result.Found.Should().BeTrue();
        result.Solution.Should().Be("Solution text");
        result.SolutionId.Should().NotBeNull();
    }
}
