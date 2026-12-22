using System.Net.Sockets;
using Xunit;

namespace IdempotencyEngine.Tests.Integration;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class IntegrationFactAttribute : FactAttribute
{
    public IntegrationFactAttribute()
    {
        if (!PostgresFixture.IsContainerRuntimeAvailable())
        {
            Skip = "No container runtime available (enable podman.socket or set DOCKER_HOST).";
        }
    }
}
