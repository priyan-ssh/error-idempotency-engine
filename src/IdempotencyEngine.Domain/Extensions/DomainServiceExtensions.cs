using IdempotencyEngine.Domain.Interfaces;
using IdempotencyEngine.Domain.Services;
using Microsoft.Extensions.DependencyInjection;

namespace IdempotencyEngine.Domain.Extensions;

/// <summary>
/// Extension methods for registering domain services in DI.
/// </summary>
public static class DomainServiceExtensions
{
    /// <summary>
    /// Registers domain services, hashers, normalizers, fingerprint generators, and business services in the dependency injection container.
    /// </summary>
    /// <param name="services"></param>
    /// <returns>The updated service collection</returns>
    public static IServiceCollection AddDomainServices(this IServiceCollection services)
    {
        services.AddSingleton<IHasher, Sha256Hasher>();
        services.AddSingleton<ITextNormalizer, TextNormalizer>();
        services.AddSingleton<IFingerprintGenerator, FingerprintGenerator>();
        services.AddScoped<IIngestionService, IngestionService>();
        services.AddScoped<ILookupService, LookupService>();

        return services;
    }
}
