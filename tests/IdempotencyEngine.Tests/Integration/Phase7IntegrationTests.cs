using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using IdempotencyEngine.Data.Services.Incident;
using IdempotencyEngine.Data.Services.Ingest;
using IdempotencyEngine.Domain.Entities;
using IdempotencyEngine.Domain.Interfaces;
using IdempotencyEngine.Domain.Services;
using IdempotencyEngine.Tests.Mocks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace IdempotencyEngine.Tests.Integration;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class Phase7IntegrationTests : IAsyncLifetime
{
    private readonly PostgresFixture _fixture;
    private string _connectionString = string.Empty;
    private NpgsqlDataSource? _dataSource;

    public Phase7IntegrationTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        if (PostgresFixture.IsContainerRuntimeAvailable())
        {
            _connectionString = await _fixture.CreateMigratedDatabaseAsync("phase7");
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

    [IntegrationFact]
    public async Task NotifyAnchorCreated_DeliveredOnceOnCommit_AndNeverOnRollback()
    {
        var notifications = new List<string>();
        await using var listenConn = new NpgsqlConnection(_connectionString);
        await listenConn.OpenAsync();
        listenConn.Notification += (_, args) => notifications.Add(args.Payload);
        await using (var listenCmd = listenConn.CreateCommand())
        {
            listenCmd.CommandText = "LISTEN anchor_created;";
            await listenCmd.ExecuteNonQueryAsync();
        }

        var tx = new PostgresTransactionManager(_dataSource!);
        var rolledBackId = Guid.NewGuid();
        var committedId = Guid.NewGuid();

        // 1. Rolled-back transaction must NOT deliver NOTIFY
        Func<Task> rolledBackAct = () => tx.ExecuteInTransactionAsync<int>(async ctx =>
        {
            await ctx.InsertAnchorIfNotExistsAsync(new ProcessedIncident(
                rolledBackId, "error", "default", "h-rb", "v1", "rb", "agent",
                new float[384], "m", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            await ctx.NotifyAnchorCreatedAsync(rolledBackId);
            throw new InvalidOperationException("force rollback");
        }, CancellationToken.None);
        await rolledBackAct.Should().ThrowAsync<InvalidOperationException>();

        await listenConn.WaitAsync(TimeSpan.FromMilliseconds(150));
        notifications.Should().BeEmpty();

        // 2. Committed transaction delivers exactly one NOTIFY
        await tx.ExecuteInTransactionAsync(async ctx =>
        {
            await ctx.InsertAnchorIfNotExistsAsync(new ProcessedIncident(
                committedId, "error", "default", "h-ok", "v1", "ok", "agent",
                new float[384], "m", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            await ctx.NotifyAnchorCreatedAsync(committedId);
            return true;
        }, CancellationToken.None);

        await listenConn.WaitAsync(TimeSpan.FromSeconds(2));
        notifications.Should().ContainSingle().Which.Should().Be(committedId.ToString());
    }

    [IntegrationFact]
    public async Task OptionsValidationOnStart_InvalidThresholds_FailsStartup()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = _connectionString,
                    ["Ingestion:KnnMatchThreshold"] = "0.50",
                    ["Ingestion:KnnReviewThreshold"] = "0.20"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IEmbeddingProvider>();
                services.AddSingleton<IEmbeddingProvider>(new MockEmbeddingProvider());
            });
        });

        Action act = () => _ = factory.Services;
        act.Should().Throw<OptionsValidationException>()
            .WithMessage("*KnnMatchThreshold*");
    }

    [IntegrationFact]
    public async Task ConcurrentIngestSync_EightParallelCallsOverlappingEventIds_SingleAnchorExactCounts()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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
            });
        });

        using var client = factory.CreateClient();

        // Warm up host before firing parallel requests
        using (var warmup = await client.GetAsync("/domains"))
        {
            warmup.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 8 parallel calls sharing 4 event_ids (each event_id appears twice, collapsed_count=3 -> expected total = 4 * 3 = 12)
        var tasks = Enumerable.Range(0, 8).Select(i =>
        {
            var evtId = $"n5-evt-{i % 4}";
            var payload = JsonSerializer.Serialize(new
            {
                kind = "error",
                domain = "default",
                origin = "agent",
                samples = new[]
                {
                    new
                    {
                        event_id = evtId,
                        raw_text = "parallel storm socket timeout on port 5432",
                        context = new Dictionary<string, object> { { "host", "node-01" }, { "service", "worker" } },
                        collapsed_count = 3
                    }
                }
            });
            return client.PostAsync("/ingest/sync", new StringContent(payload, Encoding.UTF8, "application/json"));
        });

        var responses = await Task.WhenAll(tasks);
        foreach (var resp in responses)
        {
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
            resp.Dispose();
        }

        await using var conn = await _dataSource!.OpenConnectionAsync();
        (await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM ProcessedIncidents;")).Should().Be(1);
        (await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM IncidentVariants;")).Should().Be(1);
        (await conn.ExecuteScalarAsync<long>("SELECT occurrence_count FROM IncidentVariants;")).Should().Be(12);
        (await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM ProcessedIngests;")).Should().Be(4);
    }
}
