using System.Net;
using System.Net.Http.Json;
using Dapper;
using FluentAssertions;
using IdempotencyEngine.Data.Services.Incident;
using IdempotencyEngine.Data.Services.Ingest;
using IdempotencyEngine.Domain.Constants;
using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Interfaces;
using IdempotencyEngine.Domain.Options;
using IdempotencyEngine.Domain.Services;
using IdempotencyEngine.Tests.Mocks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace IdempotencyEngine.Tests.Integration;

/// <summary>
/// Regression tests for the findings of the develop-to-main review (2026-12-30).
/// </summary>
[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class ReviewFixesIntegrationTests : IAsyncLifetime
{
    private readonly PostgresFixture _fixture;
    private string _connectionString = string.Empty;
    private NpgsqlDataSource? _dataSource;

    public ReviewFixesIntegrationTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        if (PostgresFixture.IsContainerRuntimeAvailable())
        {
            _connectionString = await _fixture.CreateMigratedDatabaseAsync("reviewfix");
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

    private IngestionService CreateIngestion(IEmbeddingProvider? embedder = null, IngestionOptions? options = null)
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
            embedder ?? new MockEmbeddingProvider(),
            options: Microsoft.Extensions.Options.Options.Create(options ?? new IngestionOptions()));
    }

    private WebApplicationFactory<Program> CreateFactory(IEmbeddingProvider? embedder = null)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = _connectionString,
                    ["OnnxHardwareOptions:ExecutionProvider"] = "CPU"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IEmbeddingProvider>();
                services.AddSingleton(embedder ?? new MockEmbeddingProvider());
            });
        });
    }

    private static IngestBatchRequest Batch(params IngestSample[] samples) =>
        new("b-" + Guid.NewGuid().ToString("N"), "error", "default", "agent", null, "v1", samples);

    // ---------- M1: collapsed_count can never overflow a counter ----------

    [IntegrationFact]
    public async Task CollapsedCount_NearBigintMax_SaturatesInsteadOfFailing()
    {
        var ingest = CreateIngestion();
        var first = await ingest.IngestBatchAsync(Batch(new IngestSample("evt-sat-1", "counter overflow probe")));
        var variantId = first.Samples![0].VariantId!.Value;

        await using (var conn = await _dataSource!.OpenConnectionAsync())
        {
            await conn.ExecuteAsync(
                "UPDATE IncidentVariants SET occurrence_count = 9223372036854775000 WHERE id = @Id",
                new { Id = variantId });
        }

        var second = await ingest.IngestBatchAsync(Batch(
            new IngestSample("evt-sat-2", "counter overflow probe", null, InputLimits.MaxCollapsedCount)));

        second.Samples![0].Outcome.Should().Be("hit");
        await using var check = await _dataSource!.OpenConnectionAsync();
        var count = await check.ExecuteScalarAsync<long>(
            "SELECT occurrence_count FROM IncidentVariants WHERE id = @Id", new { Id = variantId });
        count.Should().Be(long.MaxValue);
    }

    [IntegrationFact]
    public async Task Http_CollapsedCountAboveCap_Returns422()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/ingest", new
        {
            kind = "error", domain = "default", origin = "agent",
            samples = new[] { new { event_id = "evt-cap", raw_text = "count probe", collapsed_count = long.MaxValue } }
        });

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    // ---------- M2a: NUL bytes are rejected before anything is written ----------

    [IntegrationFact]
    public async Task Http_NulInNestedContextOrKey_Returns422_AndStoresNoSampleOfTheBatch()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();
        const string body = """
            {"kind":"error","domain":"default","origin":"agent","samples":[
              {"event_id":"evt-good","raw_text":"a valid error"},
              {"event_id":"evt-nul-val","raw_text":"another error","context":{"outer":{"inner":"bad\u0000value"}}},
              {"event_id":"evt-nul-key","raw_text":"third error","context":{"bad\u0000key":"v"}}]}
            """;

        var response = await client.PostAsync("/ingest", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var problem = await response.Content.ReadAsStringAsync();
        problem.Should().Contain("Sample[1]").And.Contain("Sample[2]");
        await using var conn = await _dataSource!.OpenConnectionAsync();
        var stored = await conn.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM ProcessedIngests WHERE event_id IN ('evt-good','evt-nul-val','evt-nul-key')");
        stored.Should().Be(0);
    }

    // ---------- M2b: a failing group is reported per sample; the other groups are stored ----------

    private static string LockKeyFor(string rawText) =>
        IdempotencyEngine.Domain.Models.AdvisoryLockKey.Format(
            "error", "default", new Sha256Hasher().ComputeSha256(new TextNormalizer().Normalize(rawText)), "v1");

    private async Task<(NpgsqlConnection Conn, NpgsqlTransaction Tx)> HoldLockAsync(string rawText)
    {
        var conn = await _dataSource!.OpenConnectionAsync();
        var tx = await conn.BeginTransactionAsync();
        var held = await conn.QuerySingleAsync<bool>(
            "SELECT pg_try_advisory_xact_lock(hashtextextended(@Key, 0));", new { Key = LockKeyFor(rawText) }, tx);
        held.Should().BeTrue();
        return (conn, tx);
    }

    private static readonly IngestSample[] ThreeGroupSamples =
    {
        new("evt-g-a", "volume ran out of space", null, 2),
        new("evt-g-b", "upstream refused the connection", null, 3),
        new("evt-g-c", "certificate has expired", null, 5),
    };

    [IntegrationFact]
    public async Task Http_OneGroupLockHeld_Returns207_ThenResendStoresTheRest_WithExactCounts()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();
        var body = new
        {
            kind = "error", domain = "default", origin = "watcher",
            samples = ThreeGroupSamples.Select(s => new { event_id = s.EventId, raw_text = s.RawText, collapsed_count = s.CollapsedCount }).ToArray()
        };

        var (lockConn, lockTx) = await HoldLockAsync("upstream refused the connection");
        HttpResponseMessage partial;
        try
        {
            partial = await client.PostAsJsonAsync("/ingest", body);
        }
        finally
        {
            await lockTx.RollbackAsync();
            await lockConn.DisposeAsync();
        }

        partial.StatusCode.Should().Be(HttpStatusCode.MultiStatus);
        var first = (await partial.Content.ReadFromJsonAsync<IngestResult>(SnakeCase))!;
        first.StoredCount.Should().Be(2);
        first.FailedCount.Should().Be(1);
        first.Samples!.Select(s => s.Outcome).Should().Equal("new", "failed", "new");
        first.Samples![1].Retryable.Should().BeTrue();
        first.Samples[1].Reason.Should().Be("lock_timeout");

        var resend = await client.PostAsJsonAsync("/ingest", body);

        resend.StatusCode.Should().Be(HttpStatusCode.OK);
        var second = (await resend.Content.ReadFromJsonAsync<IngestResult>(SnakeCase))!;
        second.Samples!.Select(s => s.Outcome).Should().Equal("duplicate", "new", "duplicate");
        second.FailedCount.Should().Be(0);

        await using var conn = await _dataSource!.OpenConnectionAsync();
        var counts = (await conn.QueryAsync<long>(
            """
            SELECT v.occurrence_count FROM IncidentVariants v
            JOIN ProcessedIncidents a ON a.id = v.incident_id
            WHERE a.shape_template IN ('volume ran out of space', 'upstream refused the connection', 'certificate has expired')
            ORDER BY v.occurrence_count
            """)).ToList();
        counts.Should().Equal(2, 3, 5);
    }

    [IntegrationFact]
    public async Task Http_SingleSampleWithLockHeld_Returns503_WithRetryAfterAndPerSampleBody()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();

        var (lockConn, lockTx) = await HoldLockAsync("lonely contended error");
        HttpResponseMessage response;
        try
        {
            response = await client.PostAsJsonAsync("/ingest", new
            {
                kind = "error", domain = "default", origin = "agent",
                samples = new[] { new { event_id = "evt-503", raw_text = "lonely contended error" } }
            });
        }
        finally
        {
            await lockTx.RollbackAsync();
            await lockConn.DisposeAsync();
        }

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter?.Delta.Should().Be(TimeSpan.FromSeconds(1));
        var result = (await response.Content.ReadFromJsonAsync<IngestResult>(SnakeCase))!;
        result.Samples!.Should().ContainSingle().Which.Should().Be(
            new IngestSampleResult("evt-503", null, null, "failed", true, "lock_timeout"));
    }

    private static readonly System.Text.Json.JsonSerializerOptions SnakeCase = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower
    };

    // ---------- Nearest-neighbour searches must not lose rows to the HNSW candidate limit ----------
    // pgvector applies WHERE filters after the HNSW index scan. Its iterative scan keeps going past ef_search, but
    // only up to hnsw.max_scan_tuples or its memory budget; with enough closer rows that fail the filter (variants of
    // other anchors, anchors of another kind) it silently returns nothing. The planner may choose that plan on its own;
    // these tests force it and cap the scan, so they fail on any query that relies on a post-index filter.

    private const string SearchModel = "search-test-model";

    private static string VectorLiteral(int hotDim, double hot, double noise, int seed)
    {
        var rng = new Random(seed);
        var values = new double[384];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = noise * rng.NextDouble();
        }
        values[hotDim] = hot;
        return "[" + string.Join(",", values.Select(v => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture))) + "]";
    }

    private static float[] Basis(int dim)
    {
        var v = new float[384];
        v[dim] = 1f;
        return v;
    }

    private NpgsqlDataSource CreateIndexPreferringDataSource()
    {
        var builder = new NpgsqlConnectionStringBuilder(_connectionString)
        {
            // Prefer index order, and cap the iterative scan as a large table would: 2,000 closer decoys > 500.
            Options = "-c enable_sort=off -c enable_seqscan=off -c hnsw.max_scan_tuples=500"
        };
        return NpgsqlDataSource.Create(builder.ConnectionString);
    }

    private async Task<Guid> InsertAnchorAsync(NpgsqlConnection conn, string kind, string shape, string vector)
    {
        return await conn.QuerySingleAsync<Guid>(
            """
            INSERT INTO ProcessedIncidents (kind, domain, shape_hash, shape_version, shape_template, origin, error_embedding, embedding_model)
            VALUES (@Kind, 'default', @Shape, 'v1', @Shape, 'agent', @Vector::vector, @Model)
            RETURNING id
            """,
            new { Kind = kind, Shape = shape, Vector = vector, Model = SearchModel });
    }

    private static async Task<Guid> InsertVariantAsync(NpgsqlConnection conn, Guid anchorId, string fingerprint, string vector)
    {
        return await conn.QuerySingleAsync<Guid>(
            """
            INSERT INTO IncidentVariants (incident_id, context_fingerprint, context_embedding, embedding_model, context_json, context_sample)
            VALUES (@AnchorId, @Fp, @Vector::vector, @Model, '{}'::jsonb, '{}')
            RETURNING id
            """,
            new { AnchorId = anchorId, Fp = fingerprint, Vector = vector, Model = SearchModel });
    }

    [IntegrationFact]
    public async Task VariantKnn_FindsTheAnchorsOwnVariant_PastTwoThousandCloserDecoys()
    {
        Guid target;
        Guid targetVariant;
        await using (var conn = await _dataSource!.OpenConnectionAsync())
        {
            target = await InsertAnchorAsync(conn, "error", "knn-target", VectorLiteral(3, 1, 0, 1));
            targetVariant = await InsertVariantAsync(conn, target, "fp-target", VectorLiteral(1, 1, 0, 2));
            var decoyAnchor = await InsertAnchorAsync(conn, "error", "knn-decoys", VectorLiteral(4, 1, 0, 3));
            await conn.ExecuteAsync(
                """
                INSERT INTO IncidentVariants (incident_id, context_fingerprint, context_embedding, embedding_model, context_json, context_sample)
                SELECT @AnchorId, 'fp-decoy-' || g,
                       ('[' || array_to_string(ARRAY(SELECT CASE WHEN i = 1 THEN 1.0 ELSE random() * 0.0001 + g * 0 END FROM generate_series(1, 384) i), ',') || ']')::vector,
                       @Model, '{}'::jsonb, '{}'
                FROM generate_series(1, 2000) g
                """,
                new { AnchorId = decoyAnchor, Model = SearchModel });
            await conn.ExecuteAsync("ANALYZE IncidentVariants");
        }

        await using var forced = CreateIndexPreferringDataSource();
        var query = Basis(0);

        var viaRepository = await new VariantReadRepository(forced).FindNearestVariantAsync(target, query, SearchModel);

        await using var conn2 = await forced.OpenConnectionAsync();
        await using var tx = await conn2.BeginTransactionAsync();
        var viaIngest = await new PostgresIngestionContext(conn2, tx).FindNearestVariantKnnAsync(target, query, SearchModel, CancellationToken.None);

        viaRepository.Should().NotBeNull("the anchor has a variant, so the search must return it");
        viaRepository!.VariantId.Should().Be(targetVariant);
        viaIngest.Should().NotBeNull();
        viaIngest!.VariantId.Should().Be(targetVariant);
    }

    [IntegrationFact]
    public async Task AnchorAnn_FindsRareKindWithinThreshold_PastTwoThousandCloserAnchorsOfAnotherKind()
    {
        Guid decision;
        await using (var conn = await _dataSource!.OpenConnectionAsync())
        {
            // cosine distance to the query (axis 0) is about 0.005: well within the 0.20 threshold
            decision = await InsertAnchorAsync(conn, "decision", "ann-decision", VectorLiteral(0, 1, 0.01, 7));
            await conn.ExecuteAsync(
                """
                INSERT INTO ProcessedIncidents (kind, domain, shape_hash, shape_version, shape_template, origin, error_embedding, embedding_model)
                SELECT 'error', 'default', 'ann-decoy-' || g, 'v1', 'ann-decoy-' || g, 'agent',
                       ('[' || array_to_string(ARRAY(SELECT CASE WHEN i = 1 THEN 1.0 ELSE random() * 0.0001 + g * 0 END FROM generate_series(1, 384) i), ',') || ']')::vector,
                       @Model
                FROM generate_series(1, 2000) g
                """,
                new { Model = SearchModel });
            await conn.ExecuteAsync("ANALYZE ProcessedIncidents");
        }

        await using var forced = CreateIndexPreferringDataSource();

        var found = await new IncidentReadRepository(forced).FindNearestAnchorAsync("decision", Basis(0), SearchModel, 0.20f);
        found.Should().NotBeNull("a decision anchor lies within the threshold");
        found!.Incident.Id.Should().Be(decision);

        var repository = new IncidentReadRepository(forced);
        (await repository.FindNearestAnchorAsync("decision", Basis(5), SearchModel, 0.20f))
            .Should().BeNull("the only decision anchor is about 1.0 away, beyond the threshold");
        Func<Task> unknownKind = () => repository.FindNearestAnchorAsync("bogus", Basis(0), SearchModel, 0.20f);
        await unknownKind.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    // ---------- L1: variants created before migration 004 get their fingerprint row ----------

    [IntegrationFact]
    public async Task Migration008_BackfillsMissingFingerprintRows_SoOldVariantsAreFoundAgain()
    {
        var ingest = CreateIngestion();
        var context = new Dictionary<string, object> { ["host"] = "db-1" };
        var seeded = await ingest.IngestBatchAsync(Batch(new IngestSample("evt-old-1", "pre-004 variant", context)));
        var variantId = seeded.Samples![0].VariantId!.Value;

        await using var conn = await _dataSource!.OpenConnectionAsync();
        // Simulate a variant written before migration 004: no mapping row.
        await conn.ExecuteAsync("DELETE FROM VariantFingerprints WHERE variant_id = @Id", new { Id = variantId });

        var before = await ingest.IngestBatchAsync(Batch(new IngestSample("evt-old-2", "pre-004 variant", context)));
        before.Samples![0].Outcome.Should().Be("failed", "without the mapping row the insert path hits the unique constraint");

        for (int run = 0; run < 2; run++)
        {
            // Make DbUp apply 008 again, to prove it backfills and is safe to repeat.
            await conn.ExecuteAsync("DELETE FROM schemaversions WHERE scriptname LIKE '%008_backfill_variant_fingerprints.sql'");
            new IdempotencyEngine.Data.Services.Migrations.MigrationRunner().RunMigrations(_connectionString).Should().BeTrue();
        }

        var mapped = await conn.QuerySingleAsync<(Guid VariantId, bool Merged)>(
            "SELECT variant_id AS VariantId, merged AS Merged FROM VariantFingerprints WHERE variant_id = @Id", new { Id = variantId });
        mapped.Should().Be((variantId, false));

        var after = await ingest.IngestBatchAsync(Batch(new IngestSample("evt-old-3", "pre-004 variant", context)));
        after.Samples![0].Should().Match<IngestSampleResult>(s => s.Outcome == "hit" && s.VariantId == variantId);
    }

    // ---------- L2 and L3: identifier formats and lengths ----------

    [IntegrationFact]
    public async Task Http_BadDomainNameOrShapeVersion_Returns422_AndCreatesNothing()
    {
        await using var factory = CreateFactory();
        var client = factory.CreateClient();

        var newline = await client.PostAsJsonAsync("/domains", new { name = "abc\n" });
        var badVersion = await client.PostAsJsonAsync("/domains", new { name = "goodname", shape_version = "V 1" });
        var longDomainIngest = await client.PostAsJsonAsync("/ingest", new
        {
            kind = "error", domain = new string('d', 64), origin = "agent",
            samples = new[] { new { event_id = "evt-longdom", raw_text = "text" } }
        });
        var badRulesHash = await client.PostAsJsonAsync("/ingest", new
        {
            kind = "error", domain = "default", origin = "agent", rules_hash = "fake\nlog line",
            samples = new[] { new { event_id = "evt-rules", raw_text = "text" } }
        });

        foreach (var response in new[] { newline, badVersion, longDomainIngest, badRulesHash })
        {
            response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        }

        await using var conn = await _dataSource!.OpenConnectionAsync();
        (await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM Domains WHERE name LIKE 'abc%' OR name = 'goodname'")).Should().Be(0);
    }

    // ---------- L5: request size limits on every POST route ----------

    [IntegrationFact]
    public async Task Http_OversizedBodies_Return413_OnEveryPostRoute()
    {
        // The in-memory test server ignores [RequestSizeLimit]; Kestrel enforces it, so run this test on Kestrel.
        await using var factory = CreateFactory().WithWebHostBuilder(b => b.UseSetting("Urls", "http://127.0.0.1:0"));
        factory.UseKestrel(0);
        factory.StartServer();
        var client = factory.CreateClient();
        // Expect: 100-continue lets the server refuse before the client uploads the body, as a real client should.
        async Task<HttpResponseMessage> PostOversized(string path, int bytes)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent("{\"text\":\"" + new string('a', bytes) + "\"}", System.Text.Encoding.UTF8, "application/json")
            };
            request.Headers.ExpectContinue = true;
            return await client.SendAsync(request);
        }

        var lookup = await PostOversized("/lookup", 300 * 1024);
        var domains = await PostOversized("/domains", 100 * 1024);
        var solutions = await PostOversized($"/variants/{Guid.NewGuid()}/solutions", 1100 * 1024);
        var ingest = await PostOversized("/ingest", 9 * 1024 * 1024);

        lookup.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        domains.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        solutions.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        ingest.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge, "it was a 500 before Kestrel's rejection was mapped");
    }

    // ---------- L8: a real deadlock is retried by the transaction manager ----------

    [IntegrationFact]
    public async Task TransactionManager_RealDeadlock_IsRetried_AndBothWritesLandExactlyOnce()
    {
        var ingest = CreateIngestion();
        var seeded = await ingest.IngestBatchAsync(Batch(
            new IngestSample("evt-dl-1", "deadlock probe", new Dictionary<string, object> { ["n"] = "1" }),
            new IngestSample("evt-dl-2", "deadlock probe", new Dictionary<string, object> { ["n"] = "2" })));
        var v1 = seeded.Samples![0].VariantId!.Value;
        var v2 = seeded.Samples[1].VariantId!.Value;

        var manager = new PostgresTransactionManager(_dataSource!);
        var firstLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attemptsA = 0, attemptsB = 0;

        // Each side locks one row, waits (first attempt only) until the other has locked the other row, then
        // asks for it: Postgres detects the cycle and aborts one side with 40P01, which the manager retries.
        Task<bool> Side(Guid first, Guid second, TaskCompletionSource mine, TaskCompletionSource theirs, Func<int> nextAttempt) =>
            manager.ExecuteInTransactionAsync(async ctx =>
            {
                var attempt = nextAttempt();
                await ctx.IncrementVariantOccurrenceCountAsync(first, 1, false, CancellationToken.None);
                if (attempt == 1)
                {
                    mine.TrySetResult();
                    await theirs.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                await ctx.IncrementVariantOccurrenceCountAsync(second, 1, false, CancellationToken.None);
                return true;
            }, CancellationToken.None);

        var a = Side(v1, v2, firstLocked, secondLocked, () => Interlocked.Increment(ref attemptsA));
        var b = Side(v2, v1, secondLocked, firstLocked, () => Interlocked.Increment(ref attemptsB));
        await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(30));

        (attemptsA + attemptsB).Should().Be(3, "exactly one side was chosen as the deadlock victim and retried once");
        await using var conn = await _dataSource!.OpenConnectionAsync();
        var counts = (await conn.QueryAsync<long>(
            "SELECT occurrence_count FROM IncidentVariants WHERE id IN (@V1, @V2)", new { V1 = v1, V2 = v2 })).ToList();
        counts.Should().Equal(3, 3); // 1 from seeding + 1 from each side; the victim's first attempt was rolled back
    }
}
