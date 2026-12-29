using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using IdempotencyEngine.Domain.Dtos;
using IdempotencyEngine.Domain.Exceptions;
using IdempotencyEngine.Domain.Interfaces;
using IdempotencyEngine.Tests.Mocks;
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
public sealed class Phase2HttpIntegrationTests : IAsyncLifetime
{
    private readonly PostgresFixture _fixture;
    private string _connectionString = string.Empty;
    private NpgsqlDataSource? _dataSource;

    public Phase2HttpIntegrationTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        if (PostgresFixture.IsContainerRuntimeAvailable())
        {
            _connectionString = await _fixture.CreateMigratedDatabaseAsync("phase2_http");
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

    private WebApplicationFactory<Program> CreateFactory(Action<IServiceCollection>? configureServices = null)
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
                services.AddSingleton<IEmbeddingProvider>(new MockEmbeddingProvider());
                configureServices?.Invoke(services);
            });
        });
    }

    [IntegrationFact]
    public async Task PostIngest_Spec42Payload_SnakeCaseBindsCollapsedCount47AndReturns200()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();

        await using (var conn = await _dataSource!.OpenConnectionAsync())
        {
            await conn.ExecuteAsync(
                "INSERT INTO Domains (name, description, shape_version) VALUES ('hibernation', 'Hibernation errors', 'v1') ON CONFLICT DO NOTHING;");
        }

        const string specPayload = """
            {
              "kind": "error",
              "domain": "hibernation",
              "origin": "watcher",
              "rules_hash": "b7c1e2",
              "shape_version": "v1",
              "samples": [
                {
                  "event_id": "systemd:cursor=abc123:idx=0",
                  "raw_text": "PM: hibernation failed: I/O error, dev sda, sector 12345",
                  "context": {
                    "unit": "kernel",
                    "host": "laptop",
                    "kernel": "6.8.5",
                    "device": "sda"
                  },
                  "collapsed_count": 47
                }
              ]
            }
            """;

        using var response = await client.PostAsync("/ingest", new StringContent(specPayload, Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("processed_count").GetInt32().Should().Be(1);
        var anchorId = doc.RootElement.GetProperty("incident_id").GetGuid();

        await using (var conn = await _dataSource!.OpenConnectionAsync())
        {
            var count = await conn.ExecuteScalarAsync<long>(
                "SELECT occurrence_count FROM IncidentVariants WHERE incident_id = @AnchorId;",
                new { AnchorId = anchorId });
            count.Should().Be(47);
        }
    }

    [IntegrationFact]
    public async Task PostIngestSync_And_PostLookup_WithContext_HitsTier1()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();

        const string ingestPayload = """
            {
              "kind": "error",
              "domain": "default",
              "origin": "agent",
              "samples": [
                {
                  "event_id": "agent-evt-1",
                  "raw_text": "psql: connection to localhost:5432 failed: Connection refused",
                  "context": {
                    "host": "laptop",
                    "port": "5432"
                  },
                  "collapsed_count": 1
                }
              ]
            }
            """;

        using var ingestResp = await client.PostAsync("/ingest/sync", new StringContent(ingestPayload, Encoding.UTF8, "application/json"));
        ingestResp.StatusCode.Should().Be(HttpStatusCode.OK);

        using var ingestDoc = JsonDocument.Parse(await ingestResp.Content.ReadAsStringAsync());
        var anchorId = ingestDoc.RootElement.GetProperty("incident_id").GetGuid();

        await using (var conn = await _dataSource!.OpenConnectionAsync())
        {
            var variantId = await conn.ExecuteScalarAsync<Guid>(
                "SELECT id FROM IncidentVariants WHERE incident_id = @AnchorId LIMIT 1;",
                new { AnchorId = anchorId });

            await conn.ExecuteAsync(
                "INSERT INTO VariantSolutions (id, variant_id, text, recorded_by, verified) VALUES (@Id, @VariantId, 'systemctl start postgresql', 'human', true);",
                new { Id = Guid.NewGuid(), VariantId = variantId });
        }

        const string lookupPayload = """
            {
              "kind": "error",
              "domain": "default",
              "text": "psql: connection to localhost:5432 failed: Connection refused",
              "context": {
                "host": "laptop",
                "port": "5432"
              }
            }
            """;

        using var lookupResp = await client.PostAsync("/lookup", new StringContent(lookupPayload, Encoding.UTF8, "application/json"));
        lookupResp.StatusCode.Should().Be(HttpStatusCode.OK);

        using var lookupDoc = JsonDocument.Parse(await lookupResp.Content.ReadAsStringAsync());
        lookupDoc.RootElement.GetProperty("found").GetBoolean().Should().BeTrue();
        lookupDoc.RootElement.GetProperty("anchor_id").GetGuid().Should().Be(anchorId);
        lookupDoc.RootElement.GetProperty("solution").GetString().Should().Be("systemctl start postgresql");
        lookupDoc.RootElement.GetProperty("verified").GetBoolean().Should().BeTrue();
    }

    [IntegrationFact]
    public async Task ErrorMapping_ReturnsExpectedStatusCodesWithoutLeakingDbInternals()
    {
        // 1. Unknown domain -> 422
        await using (var factory = CreateFactory())
        using (var client = factory.CreateClient())
        {
            const string badDomain = """
                {
                  "kind": "error",
                  "domain": "missing_domain",
                  "origin": "agent",
                  "samples": [{ "event_id": "e1", "raw_text": "err", "collapsed_count": 1 }]
                }
                """;
            using var resp422 = await client.PostAsync("/ingest", new StringContent(badDomain, Encoding.UTF8, "application/json"));
            resp422.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            var body422 = await resp422.Content.ReadAsStringAsync();
            body422.Should().Contain("valid_domains");
            body422.Should().NotContain("ProcessedIncidents");
            body422.Should().NotContain("fk_");

            // 2. Invalid origin -> 422
            const string badOrigin = """
                {
                  "kind": "error",
                  "domain": "default",
                  "origin": "test",
                  "samples": [{ "event_id": "e1", "raw_text": "err", "collapsed_count": 1 }]
                }
                """;
            using var respVal = await client.PostAsync("/ingest", new StringContent(badOrigin, Encoding.UTF8, "application/json"));
            respVal.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        }

        // 3. AdvisoryLockTimeoutException -> 503 with Retry-After: 1
        await using (var lockFactory = CreateFactory(services =>
        {
            services.RemoveAll<IIngestionService>();
            services.AddScoped<IIngestionService>(_ => new ThrowingIngestionService(new AdvisoryLockTimeoutException("secret_lock_key", 1)));
        }))
        using (var client = lockFactory.CreateClient())
        {
            const string valid = """
                {
                  "kind": "error",
                  "domain": "default",
                  "origin": "agent",
                  "samples": [{ "event_id": "e1", "raw_text": "err", "collapsed_count": 1 }]
                }
                """;
            using var resp503 = await client.PostAsync("/ingest", new StringContent(valid, Encoding.UTF8, "application/json"));
            resp503.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            resp503.Headers.RetryAfter?.Delta.Should().Be(TimeSpan.FromSeconds(1));
            var body503 = await resp503.Content.ReadAsStringAsync();
            body503.Should().NotContain("secret_lock_key");
        }

        // 4. PostgresException 23503 -> 422 generic; 23505 -> 409 generic; unhandled -> 500 generic with traceId
        await using (var pgFkFactory = CreateFactory(services =>
        {
            services.RemoveAll<IIngestionService>();
            services.AddScoped<IIngestionService>(_ => new ThrowingIngestionService(
                new PostgresException("insert or update on table \"processedincidents\" violates foreign key constraint \"processedincidents_domain_fkey\"", "ERROR", "ERROR", "23503")));
        }))
        using (var client = pgFkFactory.CreateClient())
        {
            const string valid = """
                {
                  "kind": "error",
                  "domain": "default",
                  "origin": "agent",
                  "samples": [{ "event_id": "e1", "raw_text": "err", "collapsed_count": 1 }]
                }
                """;
            using var respFk = await client.PostAsync("/ingest", new StringContent(valid, Encoding.UTF8, "application/json"));
            respFk.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            var bodyFk = await respFk.Content.ReadAsStringAsync();
            bodyFk.Should().NotContain("processedincidents");
            bodyFk.Should().NotContain("constraint");
        }

        await using (var pg409Factory = CreateFactory(services =>
        {
            services.RemoveAll<IIngestionService>();
            services.AddScoped<IIngestionService>(_ => new ThrowingIngestionService(
                new PostgresException("duplicate key value violates unique constraint \"one_current_solution_per_variant\"", "ERROR", "ERROR", "23505")));
        }))
        using (var client = pg409Factory.CreateClient())
        {
            const string valid = """
                {
                  "kind": "error",
                  "domain": "default",
                  "origin": "agent",
                  "samples": [{ "event_id": "e1", "raw_text": "err", "collapsed_count": 1 }]
                }
                """;
            using var resp409 = await client.PostAsync("/ingest", new StringContent(valid, Encoding.UTF8, "application/json"));
            resp409.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var body409 = await resp409.Content.ReadAsStringAsync();
            body409.Should().NotContain("one_current_solution_per_variant");
        }

        await using (var err500Factory = CreateFactory(services =>
        {
            services.RemoveAll<ILookupService>();
            services.AddScoped<ILookupService>(_ => new ThrowingLookupService(new InvalidOperationException("internal secret connection string password=dev")));
        }))
        using (var client = err500Factory.CreateClient())
        {
            const string validLookup = """{"kind":"error","domain":"default","text":"boom"}""";
            using var resp500 = await client.PostAsync("/lookup", new StringContent(validLookup, Encoding.UTF8, "application/json"));
            resp500.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            var body500 = await resp500.Content.ReadAsStringAsync();
            body500.Should().NotContain("password=dev");
            body500.Should().Contain("trace");
        }
    }

    private sealed class ThrowingIngestionService : IIngestionService
    {
        private readonly Exception _ex;
        public ThrowingIngestionService(Exception ex) => _ex = ex;
        public Task<IngestResult> IngestBatchAsync(IngestBatchRequest request, CancellationToken ct = default) => throw _ex;
    }

    private sealed class ThrowingLookupService : ILookupService
    {
        private readonly Exception _ex;
        public ThrowingLookupService(Exception ex) => _ex = ex;
        public Task<LookupResult> LookupAsync(LookupRequest request, CancellationToken ct = default) => throw _ex;
    }
}
