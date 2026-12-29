using IdempotencyEngine.Data.Abstractions;
using IdempotencyEngine.Data.Services.Incident;
using IdempotencyEngine.Data.Services.Ingest;
using IdempotencyEngine.Data.Services.Migrations;
using IdempotencyEngine.Data.Services.Onnx;
using IdempotencyEngine.Domain.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace IdempotencyEngine.Data.Extensions;

/// <summary>
/// Extension methods for registering data, repositories, transaction managers, and embedding/onnx services in DI.
/// </summary>
public static class DataServiceExtensions
{
    public static IServiceCollection AddDataServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var connectionString = config.GetConnectionString("DefaultConnection");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException(
                    "ConnectionStrings:DefaultConnection is not configured. Set the ConnectionStrings__DefaultConnection environment variable (scripts/run-api.sh sets a local default).");
            }
            return NpgsqlDataSource.Create(connectionString);
        });
        services.AddReadRepositories();
        services.AddWriteRepositories();
        services.AddEmbeddingServices();

        return services;
    }

    public static IServiceCollection AddReadRepositories(this IServiceCollection services)
    {
        services.AddScoped<IDomainRegistry, DomainRegistry>();
        services.AddScoped<IIncidentReadRepository, IncidentReadRepository>();
        services.AddScoped<IVariantReadRepository, VariantReadRepository>();

        return services;
    }

    public static IServiceCollection AddWriteRepositories(this IServiceCollection services)
    {
        services.AddScoped<ITransactionHelper, PostgresTransactionManager>();
        services.AddScoped<ISolutionService, SolutionService>();
        services.AddTransient<IMigrationRunner, MigrationRunner>();

        return services;
    }

    public static IServiceCollection AddEmbeddingServices(this IServiceCollection services)
    {
        services.AddSingleton<IOnnxSessionOptionsFactory, ConfigurableOnnxSessionOptionsFactory>();
        services.AddSingleton<IEmbeddingProvider, OnnxEmbeddingProvider>();

        return services;
    }
}
