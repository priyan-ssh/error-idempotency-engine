using Xunit;

namespace IdempotencyEngine.Tests.Integration;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class IntegrationFactAttribute : FactAttribute
{
    private bool _requiresModel;

    public IntegrationFactAttribute()
    {
        if (!PostgresFixture.IsContainerRuntimeAvailable())
        {
            Skip = "No container runtime available (enable podman.socket or set DOCKER_HOST).";
        }
    }

    /// <summary>Also skip when the embedding model assets are missing (see <see cref="ModelAssets"/>).</summary>
    public bool RequiresModel
    {
        get => _requiresModel;
        set
        {
            _requiresModel = value;
            if (value && Skip is null && ModelAssets.MissingReason is { } reason)
            {
                Skip = reason;
            }
        }
    }
}
