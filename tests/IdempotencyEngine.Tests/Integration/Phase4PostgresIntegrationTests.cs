using IdempotencyEngine.Domain.Options;
using Dapper;
using FluentAssertions;
using IdempotencyEngine.Data.Services.Incident;
using IdempotencyEngine.Data.Services.Ingest;
using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Interfaces;
using IdempotencyEngine.Domain.Services;
using Npgsql;
using Xunit;

namespace IdempotencyEngine.Tests.Integration;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class Phase4PostgresIntegrationTests : IAsyncLifetime
{
    private readonly PostgresFixture _fixture;
    private string _connectionString = string.Empty;
    private NpgsqlDataSource? _dataSource;

    public Phase4PostgresIntegrationTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        if (PostgresFixture.IsContainerRuntimeAvailable())
        {
            _connectionString = await _fixture.CreateMigratedDatabaseAsync("phase4");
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

    private sealed class ControlledVectorEmbedder : IEmbeddingProvider
    {
        private readonly Dictionary<string, float[]> _vectors = new(StringComparer.Ordinal);
        public int CallCount { get; private set; }
        public string ModelName => "controlled-test-model";
        public int Dimensions => 384;

        public void SetVector(string input, float[] vector) => _vectors[input] = vector;

        public Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken = default)
        {
            CallCount++;
            if (_vectors.TryGetValue(text, out var vec))
            {
                return Task.FromResult(vec);
            }

            // Default orthogonal basis along dim 2
            var fallback = new float[384];
            fallback[2] = 1.0f;
            return Task.FromResult(fallback);
        }

        public async Task<float[][]> GenerateBatchEmbeddingsAsync(IEnumerable<string> texts, CancellationToken cancellationToken = default)
        {
            var list = texts.ToList();
            var result = new float[list.Count][];
            for (int i = 0; i < list.Count; i++)
            {
                result[i] = await GenerateEmbeddingAsync(list[i], cancellationToken).ConfigureAwait(false);
            }
            return result;
        }
    }

    private static float[] UnitAtAngle(double cosineDistance)
    {
        // v = (cos(theta), sin(theta), 0, ...), base = (1, 0, 0, ...) -> cosine distance = 1 - cos(theta)
        double cosTheta = 1.0 - cosineDistance;
        double sinTheta = Math.Sqrt(Math.Max(0.0, 1.0 - cosTheta * cosTheta));
        var vec = new float[384];
        vec[0] = (float)cosTheta;
        vec[1] = (float)sinTheta;
        return vec;
    }

    private IngestionService CreateIngestion(IEmbeddingProvider embedder, bool autoMerge = true)
    {
        var ds = _dataSource!;
        return new IngestionService(
            new IncidentReadRepository(ds),
            new VariantReadRepository(ds),
            new DomainRegistry(ds),
            new PostgresTransactionManager(ds),
            new TextNormalizer(),
            new FingerprintGenerator(),
            new Sha256Hasher(),
            embedder,
            options: Microsoft.Extensions.Options.Options.Create(new IngestionOptions { AutoMergeVariants = autoMerge }));
    }

    private LookupService CreateLookup(IEmbeddingProvider embedder)
    {
        var ds = _dataSource!;
        return new LookupService(
            new IncidentReadRepository(ds),
            new VariantReadRepository(ds),
            new DomainRegistry(ds),
            new TextNormalizer(),
            new FingerprintGenerator(),
            new Sha256Hasher(),
            embedder);
    }

    [IntegrationFact]
    public async Task NearContext_ByDefault_GetsItsOwnVariant_AndNeverInheritsTheFixAsExact()
    {
        var embedder = new ControlledVectorEmbedder();
        var fpGen = new FingerprintGenerator();
        var v14 = new Dictionary<string, object> { { "version", "14" } };
        var v16 = new Dictionary<string, object> { { "version", "16" } };
        embedder.SetVector(fpGen.ComputeCanonicalAndFingerprint(v14).Canonical, UnitAtAngle(0.0));
        embedder.SetVector(fpGen.ComputeCanonicalAndFingerprint(v16).Canonical, UnitAtAngle(0.05));
        var ingest = CreateIngestion(embedder, autoMerge: false);

        var first = await ingest.IngestBatchAsync(new IngestBatchRequest(
            "b-d1", "error", "default", "agent", null, "v1",
            new[] { new IngestSample("evt-d-1", "upgrade failed", v14) }));
        var second = await ingest.IngestBatchAsync(new IngestBatchRequest(
            "b-d2", "error", "default", "agent", null, "v1",
            new[] { new IngestSample("evt-d-2", "upgrade failed", v16) }));

        second.Samples![0].Outcome.Should().Be("needs_review");
        second.Samples[0].VariantId.Should().NotBe(first.Samples![0].VariantId!.Value);
    }

    [IntegrationFact]
    public async Task MergedContext_LookupReportsDistance_NotExactMatch()
    {
        var embedder = new ControlledVectorEmbedder();
        var fpGen = new FingerprintGenerator();
        var baseCtx = new Dictionary<string, object> { { "version", "14" } };
        var nearCtx = new Dictionary<string, object> { { "version", "16" } };
        embedder.SetVector(fpGen.ComputeCanonicalAndFingerprint(baseCtx).Canonical, UnitAtAngle(0.0));
        embedder.SetVector(fpGen.ComputeCanonicalAndFingerprint(nearCtx).Canonical, UnitAtAngle(0.05));
        var ingest = CreateIngestion(embedder);

        foreach (var (eventId, ctx) in new[] { ("evt-l-1", baseCtx), ("evt-l-2", nearCtx) })
        {
            await ingest.IngestBatchAsync(new IngestBatchRequest(
                "b-" + eventId, "error", "default", "agent", null, "v1",
                new[] { new IngestSample(eventId, "upgrade failed", ctx) }));
        }

        var lookup = CreateLookup(embedder);
        var exact = await lookup.LookupAsync(new LookupRequest("error", "default", "upgrade failed", baseCtx));
        var merged = await lookup.LookupAsync(new LookupRequest("error", "default", "upgrade failed", nearCtx));

        exact.Distance.Should().BeNull();
        merged.VariantId.Should().Be(exact.VariantId!.Value);
        merged.Distance.Should().BeApproximately(0.05f, 1e-3f);
    }

    [IntegrationFact]
    public async Task ReplayedEventId_WithNewText_CreatesNoAnchor()
    {
        var ingest = CreateIngestion(new ControlledVectorEmbedder());
        IngestBatchRequest Batch(string text) => new(
            "b-r", "error", "default", "agent", null, "v1", new[] { new IngestSample("evt-replay", text) });

        await ingest.IngestBatchAsync(Batch("first text"));
        var replay = await ingest.IngestBatchAsync(Batch("entirely different text"));

        replay.IncidentId.Should().BeNull();
        replay.ProcessedCount.Should().Be(0);
        replay.Samples![0].Outcome.Should().Be("duplicate");
        replay.Samples[0].AnchorId.Should().BeNull();
        replay.Samples[0].VariantId.Should().BeNull();

        await using var conn = await _dataSource!.OpenConnectionAsync();
        (await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM ProcessedIncidents;")).Should().Be(1);
    }

    [IntegrationFact]
    public async Task Migrations_AlignColumnsWithSpec()
    {
        await using var conn = await _dataSource!.OpenConnectionAsync();

        var solCols = (await conn.QueryAsync<string>(
            "SELECT column_name FROM information_schema.columns WHERE table_name = 'variantsolutions';")).ToList();
        solCols.Should().Contain(new[] { "id", "variant_id", "text", "recorded_by", "verified", "recorded_at", "superseded_at", "superseded_reason" });
        solCols.Should().NotContain(new[] { "solution_text", "patch_content", "solution_type", "confidence_score" });

        var failCols = (await conn.QueryAsync<string>(
            "SELECT column_name FROM information_schema.columns WHERE table_name = 'solutionfailures';")).ToList();
        failCols.Should().Contain(new[] { "id", "variant_id", "solution_id", "note", "recorded_by", "recorded_at" });
        failCols.Should().NotContain("failure_reason");

        var sysConfigType = await conn.ExecuteScalarAsync<string>(
            "SELECT data_type FROM information_schema.columns WHERE table_name = 'systemconfig' AND column_name = 'value';");
        sysConfigType.Should().Be("text");

        var contextSampleNullable = await conn.ExecuteScalarAsync<string>(
            "SELECT is_nullable FROM information_schema.columns WHERE table_name = 'incidentvariants' AND column_name = 'context_sample';");
        contextSampleNullable.Should().Be("NO");

        var vfExists = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM information_schema.tables WHERE table_name = 'variantfingerprints';");
        vfExists.Should().Be(1);
    }

    [IntegrationFact]
    public async Task CanonicalContext_NeverStoresRawText_AndNormalizesScalars()
    {
        var embedder = new ControlledVectorEmbedder();
        var ingest = CreateIngestion(embedder);

        const string rawLine = "psql connection refused on 10.0.0.1 pid 4242";
        var res = await ingest.IngestBatchAsync(new IngestBatchRequest(
            "b-h5", "error", "default", "agent", null, "v1",
            new[]
            {
                new IngestSample("evt-h5-1", rawLine, new Dictionary<string, object> { { "pid", 42 }, { "host", "db-01" } })
            }));

        res.ProcessedCount.Should().Be(1);

        await using var conn = await _dataSource!.OpenConnectionAsync();
        var variant = await conn.QuerySingleAsync<(string ContextJson, string ContextSample)>(
            "SELECT context_json::text AS ContextJson, context_sample AS ContextSample FROM IncidentVariants WHERE incident_id = @Id;",
            new { Id = res.IncidentId!.Value });

        variant.ContextSample.Should().Be("{\"host\":\"db-01\",\"pid\":\"42\"}");
        variant.ContextJson.Should().NotContain(rawLine);
        variant.ContextSample.Should().NotContain(rawLine);
        variant.ContextSample.Should().NotContain("10.0.0.1");

        var anchorTemplate = await conn.ExecuteScalarAsync<string>(
            "SELECT shape_template FROM ProcessedIncidents WHERE id = @Id;",
            new { Id = res.IncidentId!.Value });
        anchorTemplate.Should().Be("psql connection refused on <IP_ADDRESS> pid <PROCESS_ID>");
        anchorTemplate.Should().NotContain(rawLine);

        // Second ingest with string "42" and reversed keys hits Case A (0 embeddings!)
        int callsBefore = embedder.CallCount;
        var res2 = await ingest.IngestBatchAsync(new IngestBatchRequest(
            "b-h5-2", "error", "default", "agent", null, "v1",
            new[]
            {
                new IngestSample("evt-h5-2", rawLine, new Dictionary<string, object> { { "host", "db-01" }, { "pid", "42" } })
            }));

        embedder.CallCount.Should().Be(callsBefore);
        res2.Samples.Should().ContainSingle().Which.Outcome.Should().Be("hit");
    }

    [IntegrationFact]
    public async Task KnnMerge_RecordsVariantFingerprint_SoNextIngestIsCaseA()
    {
        var embedder = new ControlledVectorEmbedder();
        var fpGen = new FingerprintGenerator();

        var ctxBase = new Dictionary<string, object> { { "cause", "base" } };
        var ctxMerged = new Dictionary<string, object> { { "cause", "near" } };
        var (canonBase, fpBase) = fpGen.ComputeCanonicalAndFingerprint(ctxBase);
        var (canonMerged, fpMerged) = fpGen.ComputeCanonicalAndFingerprint(ctxMerged);

        embedder.SetVector(canonBase, UnitAtAngle(0.0));
        embedder.SetVector(canonMerged, UnitAtAngle(0.05));

        var ingest = CreateIngestion(embedder);

        // 1. Base variant created
        var r1 = await ingest.IngestBatchAsync(new IngestBatchRequest(
            "b-m1", "error", "default", "agent", null, "v1",
            new[] { new IngestSample("evt-m-1", "service failed to start", ctxBase) }));
        var baseVariantId = r1.Samples![0].VariantId!.Value;
        r1.Samples[0].Outcome.Should().Be("new");

        // 2. Near vector at 0.05 merges into baseVariantId and inserts VariantFingerprints(merged=true)
        var r2 = await ingest.IngestBatchAsync(new IngestBatchRequest(
            "b-m2", "error", "default", "agent", null, "v1",
            new[] { new IngestSample("evt-m-2", "service failed to start", ctxMerged, CollapsedCount: 4) }));
        r2.Samples![0].Outcome.Should().Be("merged");
        r2.Samples[0].VariantId.Should().Be(baseVariantId);

        await using (var conn = await _dataSource!.OpenConnectionAsync())
        {
            var vf = await conn.QuerySingleAsync<(Guid VariantId, bool Merged, double? Distance)>(
                "SELECT variant_id AS VariantId, merged AS Merged, distance AS Distance FROM VariantFingerprints WHERE incident_id = @AnchorId AND context_fingerprint = @Fp;",
                new { AnchorId = r1.IncidentId!.Value, Fp = fpMerged });
            vf.VariantId.Should().Be(baseVariantId);
            vf.Merged.Should().BeTrue();
            vf.Distance.Should().BeApproximately(0.05, 1e-3);
        }

        // 3. Third ingest with merged fingerprint hits Case A (0 embedding calls!)
        int callsBefore = embedder.CallCount;
        var r3 = await ingest.IngestBatchAsync(new IngestBatchRequest(
            "b-m3", "error", "default", "agent", null, "v1",
            new[] { new IngestSample("evt-m-3", "service failed to start", ctxMerged) }));
        embedder.CallCount.Should().Be(callsBefore);
        r3.Samples![0].Outcome.Should().Be("hit");
        r3.Samples[0].VariantId.Should().Be(baseVariantId);
    }

    [IntegrationFact]
    public async Task SingleBatch_CoversAllFiveOutcomes_HitMergedNewNeedsReviewDuplicate()
    {
        var embedder = new ControlledVectorEmbedder();
        var fpGen = new FingerprintGenerator();

        var ctxHit = new Dictionary<string, object> { { "k", "hit" } };
        var ctxMerge = new Dictionary<string, object> { { "k", "merge" } };
        var ctxReview = new Dictionary<string, object> { { "k", "review" } };
        var ctxNew = new Dictionary<string, object> { { "k", "new" } };

        embedder.SetVector(fpGen.ComputeCanonicalAndFingerprint(ctxHit).Canonical, UnitAtAngle(0.0));
        embedder.SetVector(fpGen.ComputeCanonicalAndFingerprint(ctxMerge).Canonical, UnitAtAngle(0.05));
        embedder.SetVector(fpGen.ComputeCanonicalAndFingerprint(ctxReview).Canonical, UnitAtAngle(0.15));
        embedder.SetVector(fpGen.ComputeCanonicalAndFingerprint(ctxNew).Canonical, UnitAtAngle(1.0));

        var ingest = CreateIngestion(embedder);

        // Seed anchor + hit variant
        var seed = await ingest.IngestBatchAsync(new IngestBatchRequest(
            "b-seed", "error", "default", "agent", null, "v1",
            new[] { new IngestSample("evt-seed", "batch outcome test", ctxHit) }));
        var hitVariantId = seed.Samples![0].VariantId;

        // One batch with: duplicate(evt-seed), hit(evt-hit), merged(evt-merge), needs_review(evt-review), new(evt-new)
        var batch = await ingest.IngestBatchAsync(new IngestBatchRequest(
            "b-all5", "error", "default", "agent", null, "v1",
            new[]
            {
                new IngestSample("evt-seed", "batch outcome test", ctxHit),
                new IngestSample("evt-hit", "batch outcome test", ctxHit),
                new IngestSample("evt-merge", "batch outcome test", ctxMerge),
                new IngestSample("evt-review", "batch outcome test", ctxReview),
                new IngestSample("evt-new", "batch outcome test", ctxNew)
            }));

        batch.Samples.Should().HaveCount(5);
        batch.Samples![0].Should().Be(new IngestSampleResult("evt-seed", seed.IncidentId!.Value, hitVariantId, "duplicate"));
        batch.Samples[1].Should().Be(new IngestSampleResult("evt-hit", seed.IncidentId.Value, hitVariantId, "hit"));
        batch.Samples[2].Outcome.Should().Be("merged");
        batch.Samples[2].VariantId.Should().Be(hitVariantId);
        batch.Samples[3].Outcome.Should().Be("needs_review");
        batch.Samples[4].Outcome.Should().Be("new");
        batch.ProcessedCount.Should().Be(4);
    }
}
