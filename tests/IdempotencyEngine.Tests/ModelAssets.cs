using Xunit;

namespace IdempotencyEngine.Tests;

/// <summary>
/// The embedding model, its vocabulary and the ONNX Runtime libraries are not in git; scripts/setup-onnx-runtimes.sh
/// downloads them. Tests that need them are skipped, with that instruction, rather than failing on a fresh clone.
/// </summary>
internal static class ModelAssets
{
    public static string? MissingReason { get; } = FindMissing();

    private static string? FindMissing()
    {
        var baseDir = AppContext.BaseDirectory;
        var required = new[]
        {
            Path.Combine(baseDir, "Models", "all-MiniLM-L6-v2.onnx"),
            Path.Combine(baseDir, "Models", "vocab.txt"),
            Path.Combine(baseDir, "Runtimes", "linux-x64", "native", "libonnxruntime.so"),
        };
        var missing = required.Where(p => !File.Exists(p)).Select(Path.GetFileName).ToList();
        return missing.Count == 0
            ? null
            : $"Embedding model assets missing ({string.Join(", ", missing)}). Run scripts/setup-onnx-runtimes.sh.";
    }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequiresModelFactAttribute : FactAttribute
{
    public RequiresModelFactAttribute()
    {
        if (ModelAssets.MissingReason is { } reason)
        {
            Skip = reason;
        }
    }
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequiresModelTheoryAttribute : TheoryAttribute
{
    public RequiresModelTheoryAttribute()
    {
        if (ModelAssets.MissingReason is { } reason)
        {
            Skip = reason;
        }
    }
}
