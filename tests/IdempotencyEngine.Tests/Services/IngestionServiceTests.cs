using System.ComponentModel.DataAnnotations;
using FluentAssertions;
using IdempotencyEngine.Domain.Constants;
using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Entities;
using IdempotencyEngine.Domain.Exceptions;
using IdempotencyEngine.Domain.Interfaces;
using IdempotencyEngine.Domain.Options;
using IdempotencyEngine.Domain.Services;
using IdempotencyEngine.Tests.Mocks;
using Microsoft.Extensions.Options;
using Xunit;

namespace IdempotencyEngine.Tests.Services;

public class IngestionServiceTests
{
    private class FakeIncidentReadRepo : IIncidentReadRepository
    {
        public ProcessedIncident? IncidentToReturn { get; set; }
        public IReadOnlyList<string> ValidDomains { get; set; } = new[] { "default" };
        public Task<ProcessedIncident?> GetIncidentByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult(IncidentToReturn);
        public Task<ProcessedIncident?> GetIncidentByShapeAsync(string kind, string domain, string shapeHash, string shapeVersion, CancellationToken cancellationToken = default) => Task.FromResult(IncidentToReturn);
        public Task<AnchorAnnResult?> FindNearestAnchorAsync(string kind, float[] errorVector, string activeModel, float threshold, CancellationToken ct = default) => Task.FromResult<AnchorAnnResult?>(null);
        public Task<IReadOnlyList<string>> GetValidDomainsAsync(CancellationToken cancellationToken = default) => Task.FromResult(ValidDomains);
    }

    private class FakeVariantReadRepo : IVariantReadRepository
    {
        public IncidentVariant? VariantToReturn { get; set; }
        public IReadOnlyDictionary<string, Guid>? FingerprintsToReturn { get; set; }

        public Task<ExactLookupRow?> LookupExactMatchAsync(string kind, string domain, string shapeHash, string shapeVersion, string contextFingerprint, CancellationToken ct = default) => Task.FromResult<ExactLookupRow?>(null);

        public Task<IReadOnlyDictionary<string, Guid>> GetVariantIdsByFingerprintsAsync(Guid incidentId, IEnumerable<string> fingerprints, CancellationToken cancellationToken = default)
        {
            if (FingerprintsToReturn is not null)
            {
                return Task.FromResult(FingerprintsToReturn);
            }

            if (VariantToReturn is not null)
            {
                var dict = fingerprints.Distinct().ToDictionary(fp => fp, _ => VariantToReturn.Id, StringComparer.Ordinal);
                return Task.FromResult<IReadOnlyDictionary<string, Guid>>(dict);
            }

            return Task.FromResult<IReadOnlyDictionary<string, Guid>>(new Dictionary<string, Guid>());
        }

        public Task<IncidentVariant?> GetVariantByFingerprintAsync(Guid incidentId, IEnumerable<string> contextFingerprint, CancellationToken cancellationToken = default) => Task.FromResult(VariantToReturn);
        public Task<IncidentVariant?> GetVariantByIdAsync(Guid variantId, CancellationToken cancellationToken = default) => Task.FromResult(VariantToReturn);
        public Task<VariantKNNResult?> FindNearestVariantAsync(Guid incidentId, float[] contextVector, string activeModel, CancellationToken ct = default) => Task.FromResult<VariantKNNResult?>(null);
        public Task<VariantSolution?> GetActiveSolutionByVariantIdAsync(Guid variantId, CancellationToken ct = default) => Task.FromResult<VariantSolution?>(null);
        public Task<IncidentVariant?> GetTopVariantForIncidentAsync(Guid incidentId, CancellationToken ct = default) => Task.FromResult<IncidentVariant?>(null);
    }

    private class FakeDomainRegistry : IDomainRegistry
    {
        public DomainItem? DomainToReturn { get; set; } = new DomainItem("default", "Default", "v1", DateTimeOffset.UtcNow);
        public Task<DomainItem?> GetDomainAsync(string name, CancellationToken ct = default) => Task.FromResult(DomainToReturn?.Name == name ? DomainToReturn : null);
        public Task<IReadOnlyList<DomainItem>> ListDomainsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DomainItem>>(DomainToReturn is null ? Array.Empty<DomainItem>() : new[] { DomainToReturn });
        public Task<DomainItem> CreateDomainAsync(string name, string? description, string shapeVersion = "v1", CancellationToken ct = default) => throw new NotImplementedException();
    }

    private class FakeTransactionHelper : ITransactionHelper, IIngestionTransactionContext
    {
        public bool LockAcquired { get; set; } = true;
        public bool ThrowLockTimeout { get; set; }
        public Exception? ExceptionToThrow { get; set; }
        public int LockAttempts { get; private set; }
        public int TransactionCalls { get; private set; }
        public HashSet<string> ClaimedEvents { get; } = new(StringComparer.Ordinal);
        public List<Guid> IncrementedVariants { get; } = new();
        public List<ProcessedIncident> InsertedAnchors { get; } = new();
        public List<IncidentVariant> InsertedVariants { get; } = new();

        public List<Guid> NotifiedAnchors { get; } = new();
        public VariantKNNResult? KnnToReturn { get; set; }
        public List<(Guid VariantId, bool Merged, double? Distance)> Fingerprints { get; } = new();

        public async Task<T> ExecuteInTransactionAsync<T>(Func<IIngestionTransactionContext, Task<T>> action, CancellationToken ct = default)
        {
            TransactionCalls++;
            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }
            return await action(this);
        }

        public Task<bool> TryAcquireAdvisoryXactLockAsync(string lockKey, CancellationToken ct = default)
        {
            LockAttempts++;
            if (ThrowLockTimeout)
            {
                return Task.FromResult(false);
            }
            return Task.FromResult(LockAcquired);
        }

        public Task<string?> TryClaimIngestEventAsync(string eventId, CancellationToken ct = default)
        {
            if (ClaimedEvents.Contains(eventId))
            {
                return Task.FromResult<string?>(null);
            }
            ClaimedEvents.Add(eventId);
            return Task.FromResult<string?>(eventId);
        }

        public Task IncrementVariantOccurrenceCountAsync(Guid variantId, long count, bool mergedByEmbedding, CancellationToken ct = default)
        {
            IncrementedVariants.Add(variantId);
            return Task.CompletedTask;
        }

        public Task<(Guid Id, bool IsNew)> InsertAnchorIfNotExistsAsync(ProcessedIncident incident, CancellationToken ct = default)
        {
            InsertedAnchors.Add(incident);
            return Task.FromResult((incident.Id, true));
        }

        public Task<Guid?> RecheckVariantByFingerprintAsync(Guid incidentId, string fingerprint, CancellationToken ct = default) => Task.FromResult<Guid?>(null);
        public Task<VariantKNNResult?> FindNearestVariantKnnAsync(Guid incidentId, float[] contextEmbedding, string embeddingModel, CancellationToken ct = default) => Task.FromResult(KnnToReturn);

        public Task InsertVariantAsync(IncidentVariant variant, CancellationToken ct = default)
        {
            InsertedVariants.Add(variant);
            return Task.CompletedTask;
        }

        public Task InsertVariantFingerprintAsync(Guid incidentId, string contextFingerprint, Guid variantId, bool merged, double? distance, CancellationToken ct = default)
        {
            Fingerprints.Add((variantId, merged, distance));
            return Task.CompletedTask;
        }

        public Task NotifyAnchorCreatedAsync(Guid anchorId, CancellationToken ct = default)
        {
            NotifiedAnchors.Add(anchorId);
            return Task.CompletedTask;
        }
    }

    private static IngestionService CreateService(
        FakeIncidentReadRepo? incidentRepo = null,
        FakeVariantReadRepo? variantRepo = null,
        FakeDomainRegistry? domainRegistry = null,
        FakeTransactionHelper? txHelper = null,
        IngestionOptions? options = null) =>
        new(
            incidentRepo ?? new FakeIncidentReadRepo(),
            variantRepo ?? new FakeVariantReadRepo(),
            domainRegistry ?? new FakeDomainRegistry(),
            txHelper ?? new FakeTransactionHelper(),
            new TextNormalizer(),
            new FingerprintGenerator(),
            new Sha256Hasher(),
            new MockEmbeddingProvider(),
            options: options is not null ? Options.Create(options) : null);

    [Fact]
    public async Task IngestBatchAsync_CaseA_AllVariantsHit_ZeroEmbeddingsAndIncrementsCount()
    {
        var anchorId = Guid.NewGuid();
        var variantId = Guid.NewGuid();
        var incident = new ProcessedIncident(anchorId, "error", "default", "hash1", "v1", "template", "agent", new float[384], "all-MiniLM-L6-v2", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var variant = new IncidentVariant(variantId, anchorId, "fp1", new float[384], "all-MiniLM-L6-v2", "{}", "sample", "active", false, false, 1, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        var txHelper = new FakeTransactionHelper();
        var service = CreateService(
            new FakeIncidentReadRepo { IncidentToReturn = incident },
            new FakeVariantReadRepo { VariantToReturn = variant },
            txHelper: txHelper);

        var request = new IngestBatchRequest(
            BatchId: "batch-1",
            Kind: "error",
            Domain: "default",
            Origin: "agent",
            RulesHash: null,
            ShapeVersion: "v1",
            Samples: new List<IngestSample>
            {
                new("evt-1", "some error text", new Dictionary<string, object> { { "key", "val" } })
            });

        var result = await service.IngestBatchAsync(request);

        result.Should().NotBeNull();
        result.Success.Should().BeTrue();
        result.IncidentId.Should().Be(anchorId);
        result.ProcessedCount.Should().Be(1);
        txHelper.IncrementedVariants.Should().Contain(variantId);
        txHelper.LockAttempts.Should().Be(0);
    }

    [Fact]
    public async Task IngestBatchAsync_CaseC_AnchorMissing_CreatesAnchorAndVariants()
    {
        var txHelper = new FakeTransactionHelper();
        var service = CreateService(txHelper: txHelper);

        var request = new IngestBatchRequest(
            BatchId: "batch-2",
            Kind: "error",
            Domain: "default",
            Origin: "agent",
            RulesHash: null,
            ShapeVersion: "v1",
            Samples: new List<IngestSample>
            {
                new("evt-2", "new error text", new Dictionary<string, object> { { "env", "prod" } })
            });

        var result = await service.IngestBatchAsync(request);

        result.Success.Should().BeTrue();
        result.IncidentId.Should().NotBe(Guid.Empty);
        result.ProcessedCount.Should().Be(1);
        txHelper.InsertedAnchors.Should().HaveCount(1);
        txHelper.InsertedVariants.Should().HaveCount(1);
    }

    [Fact]
    public async Task IngestBatchAsync_EventIdIdempotencyGate_SkipsDuplicateEventId()
    {
        var txHelper = new FakeTransactionHelper();
        txHelper.ClaimedEvents.Add("evt-dup");
        var service = CreateService(txHelper: txHelper);

        var request = new IngestBatchRequest(
            BatchId: "batch-3",
            Kind: "error",
            Domain: "default",
            Origin: "agent",
            RulesHash: null,
            ShapeVersion: "v1",
            Samples: new List<IngestSample> { new("evt-dup", "duplicate event") });

        var result = await service.IngestBatchAsync(request);

        result.Success.Should().BeTrue();
        result.ProcessedCount.Should().Be(0);
        result.IncidentId.Should().BeNull();
        txHelper.InsertedAnchors.Should().BeEmpty();
        txHelper.NotifiedAnchors.Should().BeEmpty();
        result.Samples![0].Outcome.Should().Be("duplicate");
        result.Samples[0].AnchorId.Should().BeNull();
        result.Samples[0].VariantId.Should().BeNull();
    }

    private static IngestBatchRequest SingleSample(IngestSample sample) =>
        new("batch-x", "error", "default", "agent", null, "v1", new List<IngestSample> { sample });

    private static async Task<(IngestResult Result, FakeTransactionHelper Tx)> IngestWithNearVariantAsync(bool autoMerge)
    {
        var nearVariant = Guid.NewGuid();
        var tx = new FakeTransactionHelper
        {
            KnnToReturn = new VariantKNNResult { VariantId = nearVariant, IncidentId = Guid.NewGuid(), Distance = 0.05 }
        };
        var service = CreateService(txHelper: tx, options: new IngestionOptions { AutoMergeVariants = autoMerge });
        var result = await service.IngestBatchAsync(SingleSample(new IngestSample("evt-near", "upgrade failed", new Dictionary<string, object> { { "version", "16" } })));
        return (result, tx);
    }

    [Fact]
    public async Task IngestBatchAsync_NearVariant_AutoMergeOff_CreatesOwnVariantNeedingReview()
    {
        var (result, tx) = await IngestWithNearVariantAsync(autoMerge: false);

        result.Samples![0].Outcome.Should().Be("needs_review");
        tx.InsertedVariants.Should().ContainSingle().Which.Status.Should().Be("needs_review");
        tx.Fingerprints.Should().ContainSingle().Which.Merged.Should().BeFalse();
        tx.IncrementedVariants.Should().BeEmpty();
    }

    [Fact]
    public async Task IngestBatchAsync_NearVariant_AutoMergeOn_MergesAndRecordsDistance()
    {
        var (result, tx) = await IngestWithNearVariantAsync(autoMerge: true);

        result.Samples![0].Outcome.Should().Be("merged");
        tx.InsertedVariants.Should().BeEmpty();
        tx.Fingerprints.Should().ContainSingle().Which.Should().Match<(Guid, bool, double?)>(f => f.Item2 && f.Item3 == 0.05);
    }

    [Fact]
    public async Task IngestBatchAsync_OverlongEventId_IsRejected()
    {
        var service = CreateService();

        Func<Task> act = () => service.IngestBatchAsync(SingleSample(new IngestSample(new string('e', 257), "text")));

        await act.Should().ThrowAsync<DomainValidationException>().WithMessage("*EventId*");
    }

    [Fact]
    public async Task IngestBatchAsync_BatchOverCharacterBudget_IsRejected()
    {
        var service = CreateService();
        var samples = Enumerable.Range(0, 140).Select(i => new IngestSample($"evt-big-{i}", new string('x', 8000))).ToList();

        Func<Task> act = () => service.IngestBatchAsync(new IngestBatchRequest("b", "error", "default", "agent", null, "v1", samples));

        await act.Should().ThrowAsync<DomainValidationException>().WithMessage("*batch*");
    }

    [Fact]
    public async Task IngestBatchAsync_LockTimeout_SleepsBetweenRetriesAndDoesNotSpin()
    {
        var txHelper = new FakeTransactionHelper { ThrowLockTimeout = true, LockAcquired = false };
        var service = CreateService(
            txHelper: txHelper,
            options: new IngestionOptions { LockBudgetMs = 2000, LockRetryIntervalMs = 50, LockRetryJitterMs = 25 });

        var request = new IngestBatchRequest(
            BatchId: "batch-4",
            Kind: "error",
            Domain: "default",
            Origin: "agent",
            RulesHash: null,
            ShapeVersion: "v1",
            Samples: new List<IngestSample> { new("evt-lock", "timeout test") });

        Func<Task> act = async () => await service.IngestBatchAsync(request);

        await act.Should().ThrowAsync<AdvisoryLockTimeoutException>();
        txHelper.LockAttempts.Should().BeInRange(20, 45);
    }

    [Fact]
    public async Task IngestBatchAsync_NonLockDatabaseException_SurfacesImmediatelyWithoutRetry()
    {
        var txHelper = new FakeTransactionHelper
        {
            ExceptionToThrow = new InvalidOperationException("FK constraint failed")
        };
        var service = CreateService(
            txHelper: txHelper,
            options: new IngestionOptions { LockBudgetMs = 2000, LockRetryIntervalMs = 50, LockRetryJitterMs = 25 });

        var request = new IngestBatchRequest(
            BatchId: "batch-err",
            Kind: "error",
            Domain: "default",
            Origin: "agent",
            RulesHash: null,
            ShapeVersion: "v1",
            Samples: new List<IngestSample> { new("evt-err", "fk failure test") });

        Func<Task> act = async () => await service.IngestBatchAsync(request);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("FK constraint failed");
        txHelper.TransactionCalls.Should().Be(1);
    }

    [Fact]
    public async Task IngestBatchAsync_UnknownDomain_ThrowsUnknownDomainExceptionWithoutOpeningTx()
    {
        var txHelper = new FakeTransactionHelper();
        var service = CreateService(
            incidentRepo: new FakeIncidentReadRepo { ValidDomains = new[] { "default", "postgres" } },
            txHelper: txHelper);

        var request = new IngestBatchRequest(
            BatchId: "batch-dom",
            Kind: "error",
            Domain: "nonexistent",
            Origin: "agent",
            RulesHash: null,
            ShapeVersion: "v1",
            Samples: new List<IngestSample> { new("evt-dom", "error text") });

        Func<Task> act = async () => await service.IngestBatchAsync(request);

        var ex = (await act.Should().ThrowAsync<UnknownDomainException>()).Which;
        ex.Domain.Should().Be("nonexistent");
        ex.ValidDomains.Should().Contain(new[] { "default", "postgres" });
        txHelper.TransactionCalls.Should().Be(0);
    }

    [Theory]
    [InlineData("invalid_kind", "default", "agent")]
    [InlineData("error", "default", "test")]
    [InlineData("error", "default", "")]
    [InlineData("error", "", "agent")]
    public async Task IngestBatchAsync_InvalidKindOriginOrDomain_ThrowsDomainValidationException(
        string kind, string domain, string origin)
    {
        var service = CreateService();
        var request = new IngestBatchRequest(
            "b-val",
            kind,
            domain,
            origin,
            null,
            "v1",
            new List<IngestSample> { new("e1", "some text") });

        Func<Task> act = async () => await service.IngestBatchAsync(request);

        await act.Should().ThrowAsync<DomainValidationException>();
    }

    [Fact]
    public async Task IngestBatchAsync_Over500Samples_ThrowsDomainValidationException()
    {
        var samples = Enumerable.Range(0, 501)
            .Select(i => new IngestSample($"evt-{i}", "error text"))
            .ToList();
        var request = new IngestBatchRequest("b-501", "error", "default", "agent", null, "v1", samples);

        var service = CreateService();
        Func<Task> act = async () => await service.IngestBatchAsync(request);
        await act.Should().ThrowAsync<DomainValidationException>();
    }

    [Fact]
    public async Task IngestBatchAsync_RawTextOver8192Chars_ThrowsDomainValidationException()
    {
        var sample = new IngestSample("evt-long", new string('a', 8193));
        var request = new IngestBatchRequest("b-long", "error", "default", "agent", null, "v1", new[] { sample });
        var service = CreateService();
        Func<Task> act = async () => await service.IngestBatchAsync(request);
        await act.Should().ThrowAsync<DomainValidationException>();
    }

    [Fact]
    public async Task IngestBatchAsync_EmptySamplesOrMissingEventIdOrBadCollapsedCount_ThrowsDomainValidationException()
    {
        var service = CreateService();

        var empty = new IngestBatchRequest("b1", "error", "default", "agent", null, "v1", Array.Empty<IngestSample>());
        await FluentActions.Awaiting(() => service.IngestBatchAsync(empty)).Should().ThrowAsync<DomainValidationException>();

        var badEvent = new IngestBatchRequest("b2", "error", "default", "agent", null, "v1", new[] { new IngestSample("", "text") });
        await FluentActions.Awaiting(() => service.IngestBatchAsync(badEvent)).Should().ThrowAsync<DomainValidationException>();

        var badCount = new IngestBatchRequest("b3", "error", "default", "agent", null, "v1", new[] { new IngestSample("e1", "text", null, 0) });
        await FluentActions.Awaiting(() => service.IngestBatchAsync(badCount)).Should().ThrowAsync<DomainValidationException>();
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(InputLimits.MaxCollapsedCount + 1)]
    [InlineData(long.MaxValue)]
    public async Task IngestBatchAsync_CollapsedCountOutOfRange_IsRejectedBeforeAnyTransaction(long count)
    {
        var tx = new FakeTransactionHelper();
        var service = CreateService(txHelper: tx);

        Func<Task> act = () => service.IngestBatchAsync(SingleSample(new IngestSample("evt-count", "text", null, count)));

        await act.Should().ThrowAsync<DomainValidationException>().WithMessage("*CollapsedCount*");
        tx.TransactionCalls.Should().Be(0);
    }

    [Fact]
    public async Task IngestBatchAsync_CollapsedCountAtCap_IsAccepted()
    {
        var service = CreateService();

        var result = await service.IngestBatchAsync(SingleSample(new IngestSample("evt-cap", "text", null, InputLimits.MaxCollapsedCount)));

        result.Samples![0].Outcome.Should().Be("new");
    }

    [Theory]
    [InlineData("raw_text")]
    [InlineData("event_id")]
    [InlineData("batch_id")]
    [InlineData("rules_hash")]
    [InlineData("shape_version")]
    [InlineData("domain")]
    public async Task IngestBatchAsync_NulByteInAnyField_IsRejectedBeforeAnyTransaction(string field)
    {
        var tx = new FakeTransactionHelper();
        var service = CreateService(txHelper: tx);
        const string bad = "has\0nul";
        var request = new IngestBatchRequest(
            field == "batch_id" ? bad : "b-nul",
            "error",
            field == "domain" ? bad : "default",
            "agent",
            field == "rules_hash" ? bad : null,
            field == "shape_version" ? bad : "v1",
            new[] { new IngestSample(field == "event_id" ? bad : "evt-nul", field == "raw_text" ? bad : "text") });

        Func<Task> act = () => service.IngestBatchAsync(request);

        await act.Should().ThrowAsync<DomainValidationException>().WithMessage("*NUL*");
        tx.TransactionCalls.Should().Be(0);
    }

    [Fact]
    public async Task IngestBatchAsync_NulInContext_ReportsEveryBadSampleAndWritesNothing()
    {
        var tx = new FakeTransactionHelper();
        var service = CreateService(txHelper: tx);
        var nested = new Dictionary<string, object> { ["outer"] = new Dictionary<string, object> { ["inner"] = "bad\0value" } };
        var badKey = new Dictionary<string, object> { ["bad\0key"] = "v" };
        var request = new IngestBatchRequest("b-ctx", "error", "default", "agent", null, "v1", new[]
        {
            new IngestSample("evt-0", "first error", nested),
            new IngestSample("evt-1", "second error", new Dictionary<string, object> { ["ok"] = "fine" }),
            new IngestSample("evt-2", "third error", badKey),
        });

        Func<Task> act = () => service.IngestBatchAsync(request);

        var ex = (await act.Should().ThrowAsync<DomainValidationException>()).Which;
        ex.Errors.Should().HaveCount(2);
        ex.Errors.Should().Contain(e => e.StartsWith("Sample[0]")).And.Contain(e => e.StartsWith("Sample[2]"));
        tx.TransactionCalls.Should().Be(0);
    }
}
