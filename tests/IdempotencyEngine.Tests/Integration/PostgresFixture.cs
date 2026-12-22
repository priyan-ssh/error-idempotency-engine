using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using IdempotencyEngine.Data.Services.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace IdempotencyEngine.Tests.Integration;

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "PostgresIntegration";
}

public sealed class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;

    static PostgresFixture()
    {
        ConfigurePodmanEnvironmentIfNeeded();
    }

    public static bool IsContainerRuntimeAvailable()
    {
        ConfigurePodmanEnvironmentIfNeeded();

        var dockerHost = Environment.GetEnvironmentVariable("DOCKER_HOST");
        if (!string.IsNullOrWhiteSpace(dockerHost))
        {
            if (dockerHost.StartsWith("unix://", StringComparison.OrdinalIgnoreCase))
            {
                var sockPath = dockerHost["unix://".Length..];
                return File.Exists(sockPath);
            }

            return true;
        }

        return File.Exists("/var/run/docker.sock") || FindPodmanSocket() is not null;
    }

    private static string? FindPodmanSocket()
    {
        var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(runtimeDir))
        {
            var candidate = Path.Combine(runtimeDir, "podman", "podman.sock");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var uidSocket = $"/run/user/{Environment.GetEnvironmentVariable("UID") ?? "1000"}/podman/podman.sock";
        return File.Exists(uidSocket) ? uidSocket : null;
    }

    private static void ConfigurePodmanEnvironmentIfNeeded()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOCKER_HOST")) ||
            File.Exists("/var/run/docker.sock"))
        {
            return;
        }

        var podmanSock = FindPodmanSocket();
        if (podmanSock is not null)
        {
            Environment.SetEnvironmentVariable("DOCKER_HOST", $"unix://{podmanSock}");
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TESTCONTAINERS_RYUK_DISABLED")))
            {
                Environment.SetEnvironmentVariable("TESTCONTAINERS_RYUK_DISABLED", "true");
            }
        }
    }

    public async Task InitializeAsync()
    {
        if (!IsContainerRuntimeAvailable())
        {
            return;
        }

        _container = new PostgreSqlBuilder("pgvector/pgvector:pg16")
            .WithDatabase("postgres")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .WithWaitStrategy(Wait.ForUnixContainer().AddCustomWaitStrategy(new NpgsqlReadyWaitStrategy()))
            .Build();

        await _container.StartAsync();
    }

    private sealed class NpgsqlReadyWaitStrategy : IWaitUntil
    {
        public async Task<bool> UntilAsync(IContainer container)
        {
            if (container is not PostgreSqlContainer pg)
            {
                return false;
            }

            try
            {
                await using var conn = new NpgsqlConnection(pg.GetConnectionString());
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT 1;";
                await cmd.ExecuteScalarAsync();
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    public async Task<string> CreateMigratedDatabaseAsync(string? prefix = null)
    {
        if (_container is null)
        {
            throw new InvalidOperationException("Postgres container was not started because no container runtime is available.");
        }

        var safePrefix = string.IsNullOrWhiteSpace(prefix) ? "test" : prefix.ToLowerInvariant();
        var dbName = $"{safePrefix}_{Guid.NewGuid():N}";

        await using (var conn = new NpgsqlConnection(_container.GetConnectionString()))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"CREATE DATABASE \"{dbName}\";";
            await cmd.ExecuteNonQueryAsync();
        }

        var builder = new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Database = dbName
        };
        var dbConnectionString = builder.ConnectionString;

        var runner = new MigrationRunner();
        if (!runner.RunMigrations(dbConnectionString))
        {
            throw new InvalidOperationException($"DbUp migrations failed for test database '{dbName}'.");
        }

        return dbConnectionString;
    }
}
