using Dapper;
using FluentAssertions;
using IdempotencyEngine.Data.Services.Incident;
using IdempotencyEngine.Data.Services.Ingest;
using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Entities;
using IdempotencyEngine.Domain.Exceptions;
using IdempotencyEngine.Domain.Interfaces;
using IdempotencyEngine.Domain.Models;
using IdempotencyEngine.Domain.Options;
using IdempotencyEngine.Domain.Services;
using IdempotencyEngine.Tests.Mocks;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace IdempotencyEngine.Tests.Integration;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class Phase1PostgresIntegrationTests : IAsyncLifetime
{
    private readonly PostgresFixture _fixture;
    private string _connectionString = string.Empty;
    private NpgsqlDataSource? _dataSource;

    public Phase1PostgresIntegrationTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        if (PostgresFixture.IsContainerRuntimeAvailable())
        {
            _connectionString = await _fixture.CreateMigratedDatabaseAsync("phase1");
            _dataSource = NpgsqlDataSource.Create(_connectionString);
        }
    }

    public async Task DisposeAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }
    }

    private (IngestionService Ingest, LookupService Lookup, DomainRegistry Domains, IncidentReadRepository Incidents, VariantReadRepository Variants, PostgresTransactionManager Tx) CreateStack(
        IEmbeddingProvider? embedder = null,
        IngestionOptions? options = null)
    {
        var ds = _dataSource!;
        var domains = new DomainRegistry(ds);
        var incidents = new IncidentReadRepository(ds);
        var variants = new VariantReadRepository(ds);
        var tx = new PostgresTransactionManager(ds);
        var normalizer = new TextNormalizer();
        var fp = new FingerprintGenerator();
        var hasher = new Sha256Hasher();
        var emb = embedder ?? new MockEmbeddingProvider();

        var ingest = new IngestionService(
            incidents, variants, domains, tx, normalizer, fp, hasher, emb,
            options: options is not null ? Options.Create(options) : null);
        var lookup = new LookupService(incidents, variants, domains, normalizer, fp, hasher, emb);

        return (ingest, lookup, domains, incidents, variants, tx);
    }

    [IntegrationFact]
    public async Task Repositories_AllMethodsWorkOnRealPostgresIncludingVectorQueries()
    {
        var (_, _, domains, incidents, variants, tx) = CreateStack();

        // DomainRegistry
        var defaultDomain = await domains.GetDomainAsync("default");
        defaultDomain.Should().NotBeNull();
        defaultDomain!.ShapeVersion.Should().Be("v1");

        var createdDomain = await domains.CreateDomainAsync("postgres", "Postgres errors", "v2");
        createdDomain.ShapeVersion.Should().Be("v2");

        var validDomains = await incidents.GetValidDomainsAsync();
        validDomains.Should().Contain(new[] { "default", "postgres" });

        // Insert anchor + 2 variants + solution directly via tx/Dapper
        var anchorVec = new float[384];
        anchorVec[0] = 1.0f;
        var anchorId = Guid.NewGuid();
        var anchor = new ProcessedIncident(
            anchorId, "error", "postgres", "hash-repo-1", "v2",
            "connection refused", "agent", anchorVec, "test-model",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        var v1Id = Guid.NewGuid();
        var v2Id = Guid.NewGuid();
        var v1Vec = new float[384];
        v1Vec[0] = 1.0f;
        var v2Vec = new float[384];
        v2Vec[1] = 1.0f;

        await tx.ExecuteInTransactionAsync(async ctx =>
        {
            await ctx.InsertAnchorIfNotExistsAsync(anchor, CancellationToken.None);
            await ctx.InsertVariantAsync(new IncidentVariant(
                v1Id, anchorId, "fp-1", v1Vec, "test-model",
                "{\"host\":\"db1\"}", "{\"host\":\"db1\"}", "active", true, false, 5, 1,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), CancellationToken.None);
            await ctx.InsertVariantFingerprintAsync(anchorId, "fp-1", v1Id, false, null, CancellationToken.None);
            await ctx.InsertVariantAsync(new IncidentVariant(
                v2Id, anchorId, "fp-2", v2Vec, "test-model",
                "{\"host\":\"db2\"}", "{\"host\":\"db2\"}", "active", false, false, 12, 1,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), CancellationToken.None);
            await ctx.InsertVariantFingerprintAsync(anchorId, "fp-2", v2Id, false, null, CancellationToken.None);
            return true;
        }, CancellationToken.None);

        await using (var conn = await _dataSource!.OpenConnectionAsync())
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO VariantSolutions (id, variant_id, text, recorded_by, verified)
                VALUES (@Id, @VariantId, 'systemctl start postgresql', 'human', true);
                """,
                new { Id = Guid.NewGuid(), VariantId = v1Id });
        }

        // IncidentReadRepository
        (await incidents.GetIncidentByIdAsync(anchorId)).Should().NotBeNull();
        (await incidents.GetIncidentByShapeAsync("error", "postgres", "hash-repo-1", "v2")).Should().NotBeNull();
        var ann = await incidents.FindNearestAnchorAsync("error", anchorVec, "test-model", 0.10f);
        ann.Should().NotBeNull();
        ann!.Incident.Id.Should().Be(anchorId);
        ann.Distance.Should().BeApproximately(0.0, 1e-5);

        // VariantReadRepository
        (await variants.GetVariantByIdAsync(v1Id)).Should().NotBeNull();
        (await variants.GetVariantByFingerprintAsync(anchorId, new[] { "fp-1" }))!.Id.Should().Be(v1Id);
        var knn = await variants.FindNearestVariantAsync(anchorId, v1Vec, "test-model");
        knn.Should().NotBeNull();
        knn!.VariantId.Should().Be(v1Id);
        knn.Distance.Should().BeApproximately(0.0, 1e-5);

        var sol = await variants.GetActiveSolutionByVariantIdAsync(v1Id);
        sol.Should().NotBeNull();
        sol!.Text.Should().Be("systemctl start postgresql");

        var top = await variants.GetTopVariantForIncidentAsync(anchorId);
        top.Should().NotBeNull();
        top!.Id.Should().Be(v2Id); // highest occurrence_count (12 > 5)
    }

    [IntegrationFact]
    public async Task UnknownDomain_ThrowsUnknownDomainExceptionAndWritesNothing()
    {
        var (ingest, _, _, _, _, _) = CreateStack();

        var req = new IngestBatchRequest(
            "b-unknown", "error", "unknown_domain", "agent", null, "v1",
            new[] { new IngestSample("evt-unknown-1", "connection refused") });

        Func<Task> act = () => ingest.IngestBatchAsync(req);
        var ex = (await act.Should().ThrowAsync<UnknownDomainException>()).Which;
        ex.ValidDomains.Should().Contain("default");

        await using var conn = await _dataSource!.OpenConnectionAsync();
        (await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM ProcessedIncidents;")).Should().Be(0);
        (await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM ProcessedIngests;")).Should().Be(0);
    }

    [IntegrationFact]
    public async Task DomainShapeVersionV2_CreatesV2AnchorEvenIfClientSendsV1()
    {
        var (ingest, _, domains, incidents, _, _) = CreateStack();
        await domains.CreateDomainAsync("hibernation", "Suspend/resume", "v2");

        var req = new IngestBatchRequest(
            "b-v2", "error", "hibernation", "watcher", null, "v1",
            new[] { new IngestSample("evt-v2-1", "PM: hibernation failed") });

        var res = await ingest.IngestBatchAsync(req);
        var anchor = await incidents.GetIncidentByIdAsync(res.IncidentId!.Value);
        anchor.Should().NotBeNull();
        anchor!.ShapeVersion.Should().Be("v2");
    }

    [IntegrationFact]
    public async Task PeekByShape_FindsAnchorStoredUnderOldEmbeddingModel()
    {
        var oldEmbedder = new MockEmbeddingProvider("old-model");
        var newEmbedder = new MockEmbeddingProvider("new-model");

        var (ingestOld, _, _, _, _, _) = CreateStack(oldEmbedder);
        var res1 = await ingestOld.IngestBatchAsync(new IngestBatchRequest(
            "b-old", "error", "default", "agent", null, "v1",
            new[] { new IngestSample("evt-old-1", "disk full error", new Dictionary<string, object> { { "host", "a" } }) }));

        var (ingestNew, _, _, _, _, _) = CreateStack(newEmbedder);
        var res2 = await ingestNew.IngestBatchAsync(new IngestBatchRequest(
            "b-new", "error", "default", "agent", null, "v1",
            new[] { new IngestSample("evt-new-1", "disk full error", new Dictionary<string, object> { { "host", "a" } }) }));

        res2.IncidentId.Should().Be(res1.IncidentId);
        await using var conn = await _dataSource!.OpenConnectionAsync();
        (await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM ProcessedIncidents;")).Should().Be(1);
        (await conn.ExecuteScalarAsync<long>("SELECT occurrence_count FROM IncidentVariants WHERE incident_id = @Id;", new { Id = res1.IncidentId!.Value }))
            .Should().Be(2);
    }

    [IntegrationFact]
    public async Task AdvisoryLockHeldOnSecondConnection_TimesOutAfterBudget()
    {
        var (ingest, _, _, _, _, _) = CreateStack(options: new IngestionOptions
        {
            LockBudgetMs = 600,
            LockRetryIntervalMs = 50,
            LockRetryJitterMs = 15
        });

        var rawText = "contended lock error";
        var normalizer = new TextNormalizer();
        var hasher = new Sha256Hasher();
        var shapeHash = hasher.ComputeSha256(normalizer.Normalize(rawText));
        var lockKey = AdvisoryLockKey.Format("error", "default", shapeHash, "v1");

        await using var lockConn = await _dataSource!.OpenConnectionAsync();
        await using var lockTx = await lockConn.BeginTransactionAsync();
        var held = await lockConn.QuerySingleAsync<bool>(
            "SELECT pg_try_advisory_xact_lock(hashtextextended(@LockKey, 0));",
            new { LockKey = lockKey },
            transaction: lockTx);
        held.Should().BeTrue();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await ingest.IngestBatchAsync(new IngestBatchRequest(
            "b-contend", "error", "default", "agent", null, "v1",
            new[] { new IngestSample("evt-contend-1", rawText) }));

        result.Samples![0].Should().Be(new IngestSampleResult("evt-contend-1", null, null, "failed", true, "lock_timeout"));
        sw.Stop();
        sw.ElapsedMilliseconds.Should().BeGreaterThanOrEqualTo(500);

        await lockTx.RollbackAsync();
    }

    [IntegrationFact]
    public async Task TransactionManager_CancelledTokenDuringRollback_PreservesOriginalException()
    {
        var (_, _, _, _, _, tx) = CreateStack();
        using var cts = new CancellationTokenSource();

        Func<Task> act = () => tx.ExecuteInTransactionAsync<int>(async _ =>
        {
            cts.Cancel();
            await Task.CompletedTask;
            throw new InvalidOperationException("original business failure");
        }, cts.Token);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("original business failure");
    }

    [IntegrationFact]
    public async Task Phase1EndToEnd_CaseC_ThenCaseA_ThenDuplicateEventId_ThenLookup()
    {
        var (ingest, lookup, _, _, _, _) = CreateStack();
        var ctx = new Dictionary<string, object> { { "host", "node-1" }, { "service", "api" } };

        // Case C: brand new anchor + variant
        var resC = await ingest.IngestBatchAsync(new IngestBatchRequest(
            "b-c", "error", "default", "agent", null, "v1",
            new[] { new IngestSample("evt-e2e-1", "psql connection refused on port 5432", ctx, CollapsedCount: 2) }));
        resC.IncidentId.Should().NotBe(Guid.Empty);
        resC.ProcessedCount.Should().Be(1);

        // Case A: all fingerprints hit -> count + 3
        var resA = await ingest.IngestBatchAsync(new IngestBatchRequest(
            "b-a", "error", "default", "agent", null, "v1",
            new[] { new IngestSample("evt-e2e-2", "psql connection refused on port 5432", ctx, CollapsedCount: 3) }));
        resA.IncidentId.Should().Be(resC.IncidentId);
        resA.ProcessedCount.Should().Be(1);

        // Duplicate event_id -> idempotency gate skips update
        var resDup = await ingest.IngestBatchAsync(new IngestBatchRequest(
            "b-dup", "error", "default", "agent", null, "v1",
            new[] { new IngestSample("evt-e2e-2", "psql connection refused on port 5432", ctx, CollapsedCount: 99) }));
        resDup.ProcessedCount.Should().Be(0);

        await using (var conn = await _dataSource!.OpenConnectionAsync())
        {
            var count = await conn.ExecuteScalarAsync<long>(
                "SELECT occurrence_count FROM IncidentVariants WHERE incident_id = @Id;",
                new { Id = resC.IncidentId!.Value });
            count.Should().Be(5); // 2 + 3, duplicate 99 ignored
        }

        // Lookup for unknown error -> found: false
        var lookupMiss = await lookup.LookupAsync(new LookupRequest("error", "default", "completely unrelated memory panic", null));
        lookupMiss.Found.Should().BeFalse();
    }
}
