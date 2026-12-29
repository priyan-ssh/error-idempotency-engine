using FluentAssertions;
using IdempotencyEngine.Domain.Exceptions;
using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Entities;
using IdempotencyEngine.Domain.Interfaces;
using IdempotencyEngine.Domain.Services;
using IdempotencyEngine.Tests.Mocks;
using Xunit;

namespace IdempotencyEngine.Tests.Services;

public class LookupServiceTests
{
    private class FakeIncidentReadRepo : IIncidentReadRepository
    {
        public ProcessedIncident? IncidentToReturn { get; set; }
        public AnchorAnnResult? NearestAnchorToReturn { get; set; }

        public Task<ProcessedIncident?> GetIncidentByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult(IncidentToReturn);
        public Task<ProcessedIncident?> GetIncidentByShapeAsync(string kind, string domain, string shapeHash, string shapeVersion, CancellationToken cancellationToken = default) => Task.FromResult(IncidentToReturn);
        public Task<AnchorAnnResult?> FindNearestAnchorAsync(string kind, float[] errorVector, string activeModel, float threshold, CancellationToken ct = default) => Task.FromResult(NearestAnchorToReturn);
        public Task<IReadOnlyList<string>> GetValidDomainsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>(new[] { "default" });
    }

    private class FakeVariantReadRepo : IVariantReadRepository
    {
        public ExactLookupRow? ExactToReturn { get; set; }
        public IncidentVariant? VariantByFingerprintToReturn { get; set; }
        public IncidentVariant? VariantByIdToReturn { get; set; }
        public VariantKNNResult? KnnResultToReturn { get; set; }
        public VariantSolution? SolutionToReturn { get; set; }
        public IncidentVariant? TopVariantToReturn { get; set; }

        public Task<ExactLookupRow?> LookupExactMatchAsync(string kind, string domain, string shapeHash, string shapeVersion, string contextFingerprint, CancellationToken ct = default) => Task.FromResult(ExactToReturn);
        public Task<IReadOnlyDictionary<string, Guid>> GetVariantIdsByFingerprintsAsync(Guid incidentId, IEnumerable<string> fingerprints, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyDictionary<string, Guid>>(new Dictionary<string, Guid>());
        public Task<IncidentVariant?> GetVariantByFingerprintAsync(Guid incidentId, IEnumerable<string> contextFingerprint, CancellationToken cancellationToken = default) => Task.FromResult(VariantByFingerprintToReturn);
        public Task<IncidentVariant?> GetVariantByIdAsync(Guid variantId, CancellationToken cancellationToken = default) => Task.FromResult(VariantByIdToReturn);
        public Task<VariantKNNResult?> FindNearestVariantAsync(Guid incidentId, float[] contextVector, string activeModel, CancellationToken ct = default) => Task.FromResult(KnnResultToReturn);
        public Task<VariantSolution?> GetActiveSolutionByVariantIdAsync(Guid variantId, CancellationToken ct = default) => Task.FromResult(SolutionToReturn);
        public Task<IncidentVariant?> GetTopVariantForIncidentAsync(Guid incidentId, CancellationToken ct = default) => Task.FromResult(TopVariantToReturn);
    }

    private class FakeDomainRegistry : IDomainRegistry
    {
        public DomainItem? DomainToReturn { get; set; } = new DomainItem("default", "Default", "v1", DateTimeOffset.UtcNow);
        public Task<DomainItem?> GetDomainAsync(string name, CancellationToken ct = default) => Task.FromResult(DomainToReturn?.Name == name ? DomainToReturn : null);
        public Task<IReadOnlyList<DomainItem>> ListDomainsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DomainItem>>(DomainToReturn is null ? Array.Empty<DomainItem>() : new[] { DomainToReturn });
        public Task<DomainItem> CreateDomainAsync(string name, string? description, string shapeVersion = "v1", CancellationToken ct = default) => throw new NotImplementedException();
    }

    private static LookupService CreateService(
        FakeIncidentReadRepo incidentRepo,
        FakeVariantReadRepo variantRepo,
        FakeDomainRegistry? domainRegistry = null) =>
        new(
            incidentRepo,
            variantRepo,
            domainRegistry ?? new FakeDomainRegistry(),
            new TextNormalizer(),
            new FingerprintGenerator(),
            new Sha256Hasher(),
            new MockEmbeddingProvider());

    [Fact]
    public async Task LookupAsync_Tier1_ExactMatch_ReturnsNullDistanceAndSolutionId()
    {
        var anchorId = Guid.NewGuid();
        var variantId = Guid.NewGuid();
        var solutionId = Guid.NewGuid();

        var service = CreateService(
            new FakeIncidentReadRepo(),
            new FakeVariantReadRepo
            {
                ExactToReturn = new ExactLookupRow(anchorId, variantId, false, solutionId, "Fix the bug", true)
            });

        var result = await service.LookupAsync(new LookupRequest("error", "default", "exact error text", null));

        result.Found.Should().BeTrue();
        result.AnchorId.Should().Be(anchorId);
        result.VariantId.Should().Be(variantId);
        result.SolutionId.Should().Be(solutionId);
        result.Solution.Should().Be("Fix the bug");
        result.Distance.Should().BeNull();
        result.Verified.Should().BeTrue();
    }

    [Fact]
    public async Task LookupAsync_Tier2_VariantKnn_ReturnsFoundResult()
    {
        var anchorId = Guid.NewGuid();
        var variantId = Guid.NewGuid();
        var solutionId = Guid.NewGuid();
        var variant = new IncidentVariant(variantId, anchorId, "fp", new float[384], "all-MiniLM-L6-v2", "{}", "{}", "active", false, false, 1, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var knnResult = new VariantKNNResult { VariantId = variantId, IncidentId = anchorId, Distance = 0.10 };
        var solution = new VariantSolution(solutionId, variantId, "Fix via KNN", "agent", false, DateTimeOffset.UtcNow, null, null);

        var service = CreateService(
            new FakeIncidentReadRepo(),
            new FakeVariantReadRepo
            {
                ExactToReturn = new ExactLookupRow(anchorId, null, false, null, null, false),
                VariantByIdToReturn = variant,
                KnnResultToReturn = knnResult,
                SolutionToReturn = solution
            });

        var result = await service.LookupAsync(new LookupRequest("error", "default", "similar error text", null));

        result.Found.Should().BeTrue();
        result.AnchorId.Should().Be(anchorId);
        result.VariantId.Should().Be(variantId);
        result.SolutionId.Should().Be(solutionId);
        result.Solution.Should().Be("Fix via KNN");
        result.Distance.Should().Be(0.10f);
    }

    [Fact]
    public async Task LookupAsync_Tier3_AnchorAnn_ReturnsAnchorDistance()
    {
        var anchorId = Guid.NewGuid();
        var variantId = Guid.NewGuid();
        var solutionId = Guid.NewGuid();
        var incident = new ProcessedIncident(anchorId, "error", "default", "hash", "v1", "shape", "agent", new float[384], "all-MiniLM-L6-v2", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var variant = new IncidentVariant(variantId, anchorId, "fp", new float[384], "all-MiniLM-L6-v2", "{}", "{}", "active", false, false, 1, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var solution = new VariantSolution(solutionId, variantId, "Fix via ANN", "agent", false, DateTimeOffset.UtcNow, null, null);

        var service = CreateService(
            new FakeIncidentReadRepo
            {
                NearestAnchorToReturn = new AnchorAnnResult(incident, 0.12)
            },
            new FakeVariantReadRepo
            {
                ExactToReturn = null,
                TopVariantToReturn = variant,
                SolutionToReturn = solution
            });

        var result = await service.LookupAsync(new LookupRequest("error", "default", "brand new error matching ANN anchor", null));

        result.Found.Should().BeTrue();
        result.AnchorId.Should().Be(anchorId);
        result.SolutionId.Should().Be(solutionId);
        result.Solution.Should().Be("Fix via ANN");
        result.Distance.Should().BeApproximately(0.12f, 1e-5f);
    }

    [Fact]
    public async Task LookupAsync_Negative_FoundFalse_WhenNoMatchFound()
    {
        var service = CreateService(new FakeIncidentReadRepo(), new FakeVariantReadRepo());

        var result = await service.LookupAsync(new LookupRequest("error", "default", "completely unknown error", null));

        result.Found.Should().BeFalse();
        result.AnchorId.Should().BeNull();
        result.Solution.Should().BeNull();
    }

    [Fact]
    public async Task LookupAsync_NulInTextOrContext_IsRejected()
    {
        var service = CreateService(new FakeIncidentReadRepo(), new FakeVariantReadRepo());

        Func<Task> badText = () => service.LookupAsync(new LookupRequest("error", "default", "bad\0text", null));
        Func<Task> badContext = () => service.LookupAsync(new LookupRequest("error", "default", "text",
            new Dictionary<string, object> { ["k"] = "bad\0value" }));

        await badText.Should().ThrowAsync<DomainValidationException>().WithMessage("*NUL*");
        await badContext.Should().ThrowAsync<DomainValidationException>().WithMessage("*NUL*");
    }

    [Theory]
    [InlineData("abc\n")]
    [InlineData("Not A Domain")]
    public async Task LookupAsync_BadDomainFormat_IsRejected(string domain)
    {
        var service = CreateService(new FakeIncidentReadRepo(), new FakeVariantReadRepo());

        Func<Task> act = () => service.LookupAsync(new LookupRequest("error", domain, "text", null));

        await act.Should().ThrowAsync<DomainValidationException>().WithMessage("*Domain must be*");
    }
}
