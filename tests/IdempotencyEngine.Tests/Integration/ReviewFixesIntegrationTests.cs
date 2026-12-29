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
}
