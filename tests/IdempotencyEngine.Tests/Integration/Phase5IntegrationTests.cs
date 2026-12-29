using System.Net.Http.Json;
using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using IdempotencyEngine.Data.Services.Incident;
using IdempotencyEngine.Data.Services.Ingest;
using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Interfaces;
using IdempotencyEngine.Domain.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace IdempotencyEngine.Tests.Integration;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class Phase5IntegrationTests : IAsyncLifetime
{
    private readonly PostgresFixture _fixture;
    private string _connectionString = string.Empty;
    private NpgsqlDataSource? _dataSource;

    public Phase5IntegrationTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        if (PostgresFixture.IsContainerRuntimeAvailable())
        {
            _connectionString = await _fixture.CreateMigratedDatabaseAsync("phase5");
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

    private sealed class ScriptedEmbedder : IEmbeddingProvider
    {
        private readonly Dictionary<string, float[]> _map = new(StringComparer.Ordinal);
        public int CallCount { get; private set; }
        public string ModelName => "scripted-phase5";
        public int Dimensions => 384;

        public void Set(string text, float[] vector) => _map[text] = vector;

        public Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken = default)
        {
            CallCount++;
            if (_map.TryGetValue(text, out var v))
            {
                return Task.FromResult(v);
            }

            var fallback = new float[384];
            fallback[3] = 1.0f;
            return Task.FromResult(fallback);
        }

        public async Task<float[][]> GenerateBatchEmbeddingsAsync(IEnumerable<string> texts, CancellationToken cancellationToken = default)
        {
            var list = texts.ToList();
            var res = new float[list.Count][];
            for (int i = 0; i < list.Count; i++)
            {
                res[i] = await GenerateEmbeddingAsync(list[i], cancellationToken).ConfigureAwait(false);
            }
            return res;
        }
    }

    private static float[] UnitAtAngle(double cosineDistance)
    {
        double cosTheta = 1.0 - cosineDistance;
        double sinTheta = Math.Sqrt(Math.Max(0.0, 1.0 - cosTheta * cosTheta));
        var vec = new float[384];
        vec[0] = (float)cosTheta;
        vec[1] = (float)sinTheta;
        return vec;
    }

    private WebApplicationFactory<Program> CreateFactory(IEmbeddingProvider? customEmbedder = null)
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
            if (customEmbedder is not null)
            {
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IEmbeddingProvider>();
                    services.AddSingleton(customEmbedder);
                });
            }
        });
    }

    [IntegrationFact]
    public async Task Http_NulByteAndOversizedInput_Return422()
    {
        await using var factory = CreateFactory(new IdempotencyEngine.Tests.Mocks.MockEmbeddingProvider());
        var client = factory.CreateClient();

        var nul = await client.PostAsJsonAsync("/ingest", new
        {
            kind = "error", domain = "default", origin = "agent",
            samples = new[] { new { event_id = "evt-nul", raw_text = "bad\0byte" } }
        });
        var longLookup = await client.PostAsJsonAsync("/lookup", new { text = new string('a', 8193) });
        var longContext = await client.PostAsJsonAsync("/lookup", new
        {
            text = "x", context = new Dictionary<string, string> { ["k"] = new string('a', 8193) }
        });
        var longSolution = await client.PostAsJsonAsync($"/variants/{Guid.NewGuid()}/solutions", new { text = new string('a', 65537) });

        foreach (var response in new[] { nul, longLookup, longContext, longSolution })
        {
            response.StatusCode.Should().Be(System.Net.HttpStatusCode.UnprocessableEntity);
        }
    }

    [IntegrationFact]
    public async Task Http_OverlongIdentifiers_Return422_AndNullKindLookupWorks()
    {
        await using var factory = CreateFactory(new ScriptedEmbedder());
        var client = factory.CreateClient();

        var longEvent = await client.PostAsJsonAsync("/ingest", new
        {
            kind = "error", domain = "default", origin = "agent",
            samples = new[] { new { event_id = new string('e', 3000), raw_text = "text" } }
        });
        var longRecordedBy = await client.PostAsJsonAsync($"/variants/{Guid.NewGuid()}/solutions",
            new { text = "fix", recorded_by = new string('r', 300) });
        var longDescription = await client.PostAsJsonAsync("/domains",
            new { name = "long_desc", description = new string('d', 2000) });

        foreach (var response in new[] { longEvent, longRecordedBy, longDescription })
        {
            response.StatusCode.Should().Be(System.Net.HttpStatusCode.UnprocessableEntity);
        }

        var nullKind = await client.PostAsJsonAsync("/lookup", new { kind = (string?)null, text = "nothing recorded yet" });
        nullKind.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
    }

    [IntegrationFact]
    public async Task LookupCascade_CoversAllBranches_AndNeverReturnsAnotherVariantsFix()
    {
        var embedder = new ScriptedEmbedder();
        var normalizer = new TextNormalizer();
        var fpGen = new FingerprintGenerator();

        var ds = _dataSource!;
        var domains = new DomainRegistry(ds);
        var incidents = new IncidentReadRepository(ds);
        var variants = new VariantReadRepository(ds);
        var tx = new PostgresTransactionManager(ds);
        var hasher = new Sha256Hasher();
        var ingest = new IngestionService(incidents, variants, domains, tx, normalizer, fpGen, hasher, embedder);
        var lookup = new LookupService(incidents, variants, domains, normalizer, fpGen, hasher, embedder);
        var solutions = new SolutionService(ds);

        await domains.CreateDomainAsync("postgres", "Postgres issues", "v1");

        const string anchorText = "connection refused";
        var shape = normalizer.Normalize(anchorText);
        embedder.Set(shape, UnitAtAngle(0.0));

        var ctxFirewall = new Dictionary<string, object> { { "cause", "firewall" } };
        var ctxServiceDown = new Dictionary<string, object> { { "cause", "service_down" } };
        var ctxKnnClose = new Dictionary<string, object> { { "cause", "close_to_firewall" } };
        var ctxKnnFar = new Dictionary<string, object> { { "cause", "completely_unrelated" } };

        embedder.Set(fpGen.ComputeCanonicalAndFingerprint(ctxFirewall).Canonical, UnitAtAngle(0.0));
        embedder.Set(fpGen.ComputeCanonicalAndFingerprint(ctxKnnClose).Canonical, UnitAtAngle(0.12));
        embedder.Set(fpGen.ComputeCanonicalAndFingerprint(ctxServiceDown).Canonical, UnitAtAngle(1.0));
        embedder.Set(fpGen.ComputeCanonicalAndFingerprint(ctxKnnFar).Canonical, new float[384].Select((_, idx) => idx == 4 ? 1.0f : 0f).ToArray());

        // Ingest firewall variant (with fix) + service_down variant (NO fix)
        var ing1 = await ingest.IngestBatchAsync(new IngestBatchRequest(
            "b1", "error", "postgres", "agent", null, "v1",
            new[]
            {
                new IngestSample("e1", anchorText, ctxFirewall, 5),
                new IngestSample("e2", anchorText, ctxServiceDown, 1)
            }));
        var firewallVarId = ing1.Samples![0].VariantId!.Value;
        var serviceDownVarId = ing1.Samples[1].VariantId;

        var fwSol = await solutions.RecordSolutionAsync(firewallVarId, new RecordSolutionRequest("open port 5432", "human"));

        // Branch 1a: H2 scenario - exact variant WITHOUT solution returns solution:null, NEVER firewall's fix!
        int callsBefore = embedder.CallCount;
        var exactNoFix = await lookup.LookupAsync(new LookupRequest("error", "postgres", anchorText, ctxServiceDown));
        embedder.CallCount.Should().Be(callsBefore);
        exactNoFix.Found.Should().BeTrue();
        exactNoFix.AnchorId.Should().Be(ing1.IncidentId);
        exactNoFix.VariantId.Should().Be(serviceDownVarId);
        exactNoFix.SolutionId.Should().BeNull();
        exactNoFix.Solution.Should().BeNull();
        exactNoFix.Distance.Should().BeNull();

        // Branch 1b: exact variant WITH solution returns that solution and distance:null
        var exactWithFix = await lookup.LookupAsync(new LookupRequest("error", "postgres", anchorText, ctxFirewall));
        exactWithFix.Found.Should().BeTrue();
        exactWithFix.VariantId.Should().Be(firewallVarId);
        exactWithFix.SolutionId.Should().Be(fwSol.SolutionId);
        exactWithFix.Solution.Should().Be("open port 5432");
        exactWithFix.Distance.Should().BeNull();

        // Branch 2a: anchor hit, variant miss, KNN <= 0.20 (0.12)
        var knnHit = await lookup.LookupAsync(new LookupRequest("error", "postgres", anchorText, ctxKnnClose));
        knnHit.Found.Should().BeTrue();
        knnHit.AnchorId.Should().Be(ing1.IncidentId);
        knnHit.VariantId.Should().Be(firewallVarId);
        knnHit.Solution.Should().Be("open port 5432");
        knnHit.Distance.Should().BeApproximately(0.12f, 1e-3f);

        // Branch 2b: anchor hit, variant miss, KNN > 0.20 -> found:true, variant_id:null
        var knnMiss = await lookup.LookupAsync(new LookupRequest("error", "postgres", anchorText, ctxKnnFar));
        knnMiss.Found.Should().BeTrue();
        knnMiss.AnchorId.Should().Be(ing1.IncidentId);
        knnMiss.VariantId.Should().BeNull();
        knnMiss.Solution.Should().BeNull();
        knnMiss.Distance.Should().BeNull();

        // Branch 3a: no anchor, ANN <= 0.20 (cross-domain from 'network'!) -> top variant with ANCHOR distance (0.07)
        const string relatedShape = "database socket connection refused";
        embedder.Set(normalizer.Normalize(relatedShape), UnitAtAngle(0.07));
        var annHit = await lookup.LookupAsync(new LookupRequest("error", "network", relatedShape, null));
        annHit.Found.Should().BeTrue();
        annHit.AnchorId.Should().Be(ing1.IncidentId);
        annHit.VariantId.Should().Be(firewallVarId); // occurrence_count 5 > 1
        annHit.Solution.Should().Be("open port 5432");
        annHit.Distance.Should().BeApproximately(0.07f, 1e-3f);

        // Branch 3b: no anchor, ANN > 0.20 -> found:false
        const string unrelatedShape = "totally unrelated gpu thermal throttle";
        embedder.Set(normalizer.Normalize(unrelatedShape), new float[384].Select((_, idx) => idx == 5 ? 1.0f : 0f).ToArray());
        var annMiss = await lookup.LookupAsync(new LookupRequest("error", "network", unrelatedShape, null));
        annMiss.Found.Should().BeFalse();
        annMiss.AnchorId.Should().BeNull();
    }

    [IntegrationFact]
    public async Task DomainsEndpoints_ListCreateValidateAndConflict()
    {
        await using var factory = CreateFactory(new ScriptedEmbedder());
        using var client = factory.CreateClient();

        using var listResp = await client.GetAsync("/domains");
        listResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var listBody = await listResp.Content.ReadAsStringAsync();
        listBody.Should().Contain("default");
        foreach (var seeded in new[] { "database", "os", "network", "app", "build" })
        {
            listBody.Should().Contain($"\"{seeded}\"");
        }

        using var createResp = await client.PostAsync(
            "/domains",
            new StringContent("""{"name":"hibernation","description":"Suspend/wake issues","shape_version":"v1"}""", Encoding.UTF8, "application/json"));
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);

        using var dupResp = await client.PostAsync(
            "/domains",
            new StringContent("""{"name":"hibernation"}""", Encoding.UTF8, "application/json"));
        dupResp.StatusCode.Should().Be(HttpStatusCode.Conflict);

        using var badNameResp = await client.PostAsync(
            "/domains",
            new StringContent("""{"name":"Bad Domain Name!"}""", Encoding.UTF8, "application/json"));
        badNameResp.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [IntegrationFact(RequiresModel = true)]
    public async Task SolutionsEndpoint_SupersedeConcurrencyAndEndToEndCurlFlow()
    {
        await using var factory = CreateFactory(); // Uses real CPU ONNX provider!
        using var client = factory.CreateClient();

        // 1. Unknown variant -> 404
        using var notFoundResp = await client.PostAsync(
            $"/variants/{Guid.NewGuid()}/solutions",
            new StringContent("""{"text":"restart service","recorded_by":"agent"}""", Encoding.UTF8, "application/json"));
        notFoundResp.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // 2. End-to-end flow: create domain -> ingest -> lookup (solution:null, distance:null) -> record solution -> lookup again
        using var domResp = await client.PostAsync(
            "/domains",
            new StringContent("""{"name":"pg_ops","description":"Postgres ops"}""", Encoding.UTF8, "application/json"));
        domResp.StatusCode.Should().Be(HttpStatusCode.Created);

        const string ingestBody = """
            {
              "kind": "error",
              "domain": "pg_ops",
              "origin": "agent",
              "samples": [
                {
                  "event_id": "e2e-p5-1",
                  "raw_text": "psql connection to localhost port 5432 refused",
                  "context": { "host": "devbox", "service": "postgresql" },
                  "collapsed_count": 1
                }
              ]
            }
            """;
        using var ingResp = await client.PostAsync("/ingest/sync", new StringContent(ingestBody, Encoding.UTF8, "application/json"));
        ingResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var ingDoc = JsonDocument.Parse(await ingResp.Content.ReadAsStringAsync());
        var variantId = ingDoc.RootElement.GetProperty("samples")[0].GetProperty("variant_id").GetGuid();

        const string lookupBody = """
            {
              "kind": "error",
              "domain": "pg_ops",
              "text": "psql connection to localhost port 5432 refused",
              "context": { "host": "devbox", "service": "postgresql" }
            }
            """;
        using var look1 = await client.PostAsync("/lookup", new StringContent(lookupBody, Encoding.UTF8, "application/json"));
        look1.StatusCode.Should().Be(HttpStatusCode.OK);
        using var look1Doc = JsonDocument.Parse(await look1.Content.ReadAsStringAsync());
        look1Doc.RootElement.GetProperty("found").GetBoolean().Should().BeTrue();
        look1Doc.RootElement.GetProperty("variant_id").GetGuid().Should().Be(variantId);
        look1Doc.RootElement.GetProperty("solution").ValueKind.Should().Be(JsonValueKind.Null);
        look1Doc.RootElement.GetProperty("distance").ValueKind.Should().Be(JsonValueKind.Null);

        // Record first solution
        using var sol1Resp = await client.PostAsync(
            $"/variants/{variantId}/solutions",
            new StringContent("""{"text":"systemctl start postgresql","recorded_by":"agent"}""", Encoding.UTF8, "application/json"));
        sol1Resp.StatusCode.Should().Be(HttpStatusCode.Created);
        using var sol1Doc = JsonDocument.Parse(await sol1Resp.Content.ReadAsStringAsync());
        var sol1Id = sol1Doc.RootElement.GetProperty("solution_id").GetGuid();

        // Lookup again -> solution returned, distance:null
        using var look2 = await client.PostAsync("/lookup", new StringContent(lookupBody, Encoding.UTF8, "application/json"));
        look2.StatusCode.Should().Be(HttpStatusCode.OK);
        using var look2Doc = JsonDocument.Parse(await look2.Content.ReadAsStringAsync());
        look2Doc.RootElement.GetProperty("solution_id").GetGuid().Should().Be(sol1Id);
        look2Doc.RootElement.GetProperty("solution").GetString().Should().Be("systemctl start postgresql");
        look2Doc.RootElement.GetProperty("distance").ValueKind.Should().Be(JsonValueKind.Null);

        // Stale expected_solution_id -> 409 with current_solution_id
        var stalePayload = JsonSerializer.Serialize(new
        {
            text = "stale update",
            recorded_by = "agent",
            expected_solution_id = Guid.NewGuid(),
            reason = "test"
        });
        using var staleResp = await client.PostAsync(
            $"/variants/{variantId}/solutions",
            new StringContent(stalePayload, Encoding.UTF8, "application/json"));
        staleResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var staleDoc = JsonDocument.Parse(await staleResp.Content.ReadAsStringAsync());
        staleDoc.RootElement.GetProperty("current_solution_id").GetGuid().Should().Be(sol1Id);

        // Correct supersede -> 201
        var supersedePayload = JsonSerializer.Serialize(new
        {
            text = "systemctl enable --now postgresql",
            recorded_by = "human",
            expected_solution_id = sol1Id,
            reason = "persist across reboot"
        });
        using var sol2Resp = await client.PostAsync(
            $"/variants/{variantId}/solutions",
            new StringContent(supersedePayload, Encoding.UTF8, "application/json"));
        sol2Resp.StatusCode.Should().Be(HttpStatusCode.Created);

        // Concurrent writers on a fresh variant with expected_solution_id=null -> one 201, one 409
        const string ingestBody2 = """
            {
              "kind": "error",
              "domain": "pg_ops",
              "origin": "agent",
              "samples": [
                {
                  "event_id": "e2e-p5-2",
                  "raw_text": "out of memory killed worker process",
                  "context": { "host": "devbox-2" },
                  "collapsed_count": 1
                }
              ]
            }
            """;
        using var ingResp2 = await client.PostAsync("/ingest/sync", new StringContent(ingestBody2, Encoding.UTF8, "application/json"));
        using var ingDoc2 = JsonDocument.Parse(await ingResp2.Content.ReadAsStringAsync());
        var variant2Id = ingDoc2.RootElement.GetProperty("samples")[0].GetProperty("variant_id").GetGuid();

        var tasks = Enumerable.Range(0, 2).Select(i =>
            client.PostAsync(
                $"/variants/{variant2Id}/solutions",
                new StringContent($$"""{"text":"increase swap {{i}}","recorded_by":"agent"}""", Encoding.UTF8, "application/json")));
        var responses = await Task.WhenAll(tasks);
        var statuses = responses.Select(r => r.StatusCode).ToList();
        statuses.Should().BeEquivalentTo(new[] { HttpStatusCode.Created, HttpStatusCode.Conflict });
        foreach (var r in responses) r.Dispose();
    }
}
