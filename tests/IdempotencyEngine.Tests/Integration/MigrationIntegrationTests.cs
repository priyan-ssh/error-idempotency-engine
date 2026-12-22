using FluentAssertions;
using Npgsql;
using Xunit;

namespace IdempotencyEngine.Tests.Integration;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public sealed class MigrationIntegrationTests : IAsyncLifetime
{
    private readonly PostgresFixture _fixture;
    private string _connectionString = string.Empty;

    public MigrationIntegrationTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        if (PostgresFixture.IsContainerRuntimeAvailable())
        {
            _connectionString = await _fixture.CreateMigratedDatabaseAsync("migrations");
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [IntegrationFact]
    public async Task Migrations_CreateExpectedTablesAndVectorExtension()
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        await using (var extCmd = conn.CreateCommand())
        {
            extCmd.CommandText = "SELECT COUNT(*) FROM pg_extension WHERE extname = 'vector';";
            var extCount = Convert.ToInt64(await extCmd.ExecuteScalarAsync());
            extCount.Should().Be(1);
        }

        var tables = new List<string>();
        await using (var tblCmd = conn.CreateCommand())
        {
            tblCmd.CommandText = """
                SELECT tablename
                FROM pg_tables
                WHERE schemaname = 'public'
                ORDER BY tablename;
                """;
            await using var reader = await tblCmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        // 8 schema tables + DbUp schemaversions journal
        tables.Should().Contain(new[]
        {
            "domains",
            "incidentlinks",
            "incidentvariants",
            "processedincidents",
            "processedingests",
            "solutionfailures",
            "systemconfig",
            "variantsolutions",
            "schemaversions"
        });
    }
}
