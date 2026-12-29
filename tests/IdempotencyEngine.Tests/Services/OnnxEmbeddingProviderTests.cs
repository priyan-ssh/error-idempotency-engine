using System.Text.Json;
using FluentAssertions;
using IdempotencyEngine.Data.Services.Onnx;
using IdempotencyEngine.Domain.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IdempotencyEngine.Tests.Services;

public class OnnxEmbeddingProviderTests
{
    private static ConfigurableOnnxSessionOptionsFactory CreateCpuFactory() =>
        new(Options.Create(new OnnxHardwareOptions { ExecutionProvider = "CPU", DeviceType = "CPU" }));

    private static double CosineSimilarity(float[] a, float[] b)
    {
        double dot = 0, normA = 0, normB = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }
        return dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
    }

    [RequiresModelFact]
    public async Task GenerateEmbeddingAsync_WithValidText_Returns384DimensionUnitVector()
    {
        using var provider = new OnnxEmbeddingProvider(Options.Create(new EmbeddingOptions()), CreateCpuFactory());

        var embedding = await provider.GenerateEmbeddingAsync("connection refused");

        embedding.Should().HaveCount(384);
        var norm = Math.Sqrt(embedding.Sum(x => (double)x * x));
        norm.Should().BeApproximately(1.0, 1e-4);
    }

    [RequiresModelFact]
    public async Task GenerateEmbeddingAsync_WithNullOrEmpty_ThrowsArgumentException()
    {
        using var provider = new OnnxEmbeddingProvider(Options.Create(new EmbeddingOptions()), CreateCpuFactory());

        Func<Task> actEmpty = () => provider.GenerateEmbeddingAsync("");
        Func<Task> actWhitespace = () => provider.GenerateEmbeddingAsync("   ");

        await actEmpty.Should().ThrowAsync<ArgumentException>();
        await actWhitespace.Should().ThrowAsync<ArgumentException>();
    }

    [RequiresModelFact]
    public async Task GenerateEmbeddingAsync_LongTextsDifferingOnlyPastOneWindow_ProduceDifferentVectors()
    {
        using var provider = new OnnxEmbeddingProvider(Options.Create(new EmbeddingOptions()), CreateCpuFactory());
        var prefix = string.Concat(Enumerable.Repeat("service worker node region cluster ", 60));

        var diskFull = await provider.GenerateEmbeddingAsync(prefix + "disk full");
        var certExpired = await provider.GenerateEmbeddingAsync(prefix + "certificate expired");

        diskFull.Should().NotEqual(certExpired);
        CosineSimilarity(diskFull, certExpired).Should().BeLessThan(0.99999);
    }

    // "error" is a single WordPiece token, so N repetitions are exactly N tokens.
    private static string Tokens(int n) => string.Concat(Enumerable.Repeat("error ", n));

    [RequiresModelFact]
    public async Task GenerateEmbeddingAsync_ExactlyOneWindow_MatchesAWiderSinglePass()
    {
        using var narrow = new OnnxEmbeddingProvider(Options.Create(new EmbeddingOptions()), CreateCpuFactory());
        using var wide = new OnnxEmbeddingProvider(Options.Create(new EmbeddingOptions { MaxTokens = 512 }), CreateCpuFactory());

        var a = await narrow.GenerateEmbeddingAsync(Tokens(126));
        var b = await wide.GenerateEmbeddingAsync(Tokens(126));

        CosineSimilarity(a, b).Should().BeGreaterThanOrEqualTo(0.999);
    }

    [RequiresModelFact]
    public async Task GenerateEmbeddingAsync_OneTokenOverTheWindow_StaysUnitLengthAndCloseToASinglePass()
    {
        using var narrow = new OnnxEmbeddingProvider(Options.Create(new EmbeddingOptions()), CreateCpuFactory());
        using var wide = new OnnxEmbeddingProvider(Options.Create(new EmbeddingOptions { MaxTokens = 512 }), CreateCpuFactory());

        var a = await narrow.GenerateEmbeddingAsync(Tokens(127));
        var b = await wide.GenerateEmbeddingAsync(Tokens(127));

        Math.Sqrt(a.Sum(x => (double)x * x)).Should().BeApproximately(1.0, 1e-4);
        CosineSimilarity(a, b).Should().BeGreaterThanOrEqualTo(0.9);
    }

    [RequiresModelFact]
    public async Task GenerateEmbeddingAsync_WindowCap_IgnoresTextBeyondItButNeverFails()
    {
        var prefix = Tokens(300);
        using var capped = new OnnxEmbeddingProvider(Options.Create(new EmbeddingOptions { MaxWindows = 2 }), CreateCpuFactory());
        using var uncapped = new OnnxEmbeddingProvider(Options.Create(new EmbeddingOptions { MaxWindows = 8 }), CreateCpuFactory());

        var cappedA = await capped.GenerateEmbeddingAsync(prefix + "disk full");
        var cappedB = await capped.GenerateEmbeddingAsync(prefix + "certificate expired");
        var openA = await uncapped.GenerateEmbeddingAsync(prefix + "disk full");
        var openB = await uncapped.GenerateEmbeddingAsync(prefix + "certificate expired");

        cappedA.Should().Equal(cappedB);
        openA.Should().NotEqual(openB);
    }

    [Fact]
    public void ConfigurableOnnxSessionOptionsFactory_UnknownProvider_Throws()
    {
        var factory = new ConfigurableOnnxSessionOptionsFactory(
            Options.Create(new OnnxHardwareOptions { ExecutionProvider = "OpenVno", DeviceType = "NPU" }));

        Action act = () => factory.CreateSelectedFactory();

        act.Should().Throw<InvalidOperationException>().WithMessage("*OpenVno*");
    }

    [Fact]
    public void Constructor_WithMissingModelOrVocab_ThrowsFileNotFoundException()
    {
        Action missingModel = () => _ = new OnnxEmbeddingProvider(
            Options.Create(new EmbeddingOptions { ModelPath = "/nonexistent/model.onnx" }),
            CreateCpuFactory());
        missingModel.Should().Throw<FileNotFoundException>();

        Action missingVocab = () => _ = new OnnxEmbeddingProvider(
            Options.Create(new EmbeddingOptions { VocabPath = "/nonexistent/vocab.txt" }),
            CreateCpuFactory());
        missingVocab.Should().Throw<FileNotFoundException>();
    }

    [RequiresModelFact]
    public async Task GenerateEmbeddingAsync_Determinism_TwoProvidersProduceIdenticalOutput()
    {
        using var p1 = new OnnxEmbeddingProvider(Options.Create(new EmbeddingOptions()), CreateCpuFactory());
        using var p2 = new OnnxEmbeddingProvider(Options.Create(new EmbeddingOptions()), CreateCpuFactory());

        const string text = "psql: connection to localhost:5432 failed: Connection refused";
        var v1 = await p1.GenerateEmbeddingAsync(text);
        var v2 = await p2.GenerateEmbeddingAsync(text);

        v1.Should().Equal(v2);
    }

    [RequiresModelFact]
    public async Task GenerateBatchEmbeddingsAsync_GoldenReference_MatchesSentenceTransformersWithinTolerance()
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "golden_embeddings.json");
        File.Exists(fixturePath).Should().BeTrue($"golden fixture must exist at {fixturePath}");

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(fixturePath));
        var items = doc.RootElement.GetProperty("items").EnumerateArray().ToList();
        items.Should().HaveCount(6);

        var texts = items.Select(x => x.GetProperty("text").GetString()!).ToList();
        var references = items.Select(x =>
            x.GetProperty("embedding").EnumerateArray().Select(v => v.GetSingle()).ToArray()
        ).ToList();

        using var provider = new OnnxEmbeddingProvider(Options.Create(new EmbeddingOptions()), CreateCpuFactory());
        var actuals = await provider.GenerateBatchEmbeddingsAsync(texts);

        actuals.Should().HaveCount(6);

        for (int i = 0; i < texts.Count; i++)
        {
            var cos = CosineSimilarity(actuals[i], references[i]);
            cos.Should().BeGreaterThanOrEqualTo(0.999, $"embedding {i} ('{texts[i]}') should match sentence-transformers");
        }

        for (int i = 0; i < texts.Count; i++)
        {
            for (int j = i + 1; j < texts.Count; j++)
            {
                var actualSim = CosineSimilarity(actuals[i], actuals[j]);
                var refSim = CosineSimilarity(references[i], references[j]);
                Math.Abs(actualSim - refSim).Should().BeLessThanOrEqualTo(1e-3, $"pair ({i},{j}) similarity should match within 1e-3");
            }
        }
    }

    [Fact]
    public void ConfigurableOnnxSessionOptionsFactory_HonoursConfiguredDeviceType()
    {
        var cpuFactory = new ConfigurableOnnxSessionOptionsFactory(
            Options.Create(new OnnxHardwareOptions { ExecutionProvider = "CPU", DeviceType = "CPU" }));
        cpuFactory.CreateSelectedFactory().Should().BeOfType<CpuSessionOptionsFactory>();

        var ovCpu = new ConfigurableOnnxSessionOptionsFactory(
            Options.Create(new OnnxHardwareOptions { ExecutionProvider = "OpenVINO", DeviceType = "CPU" }));
        var selectedCpu = ovCpu.CreateSelectedFactory().Should().BeOfType<OpenVinoSessionOptionsFactory>().Subject;
        selectedCpu.DeviceType.Should().Be("CPU");

        var ovNpu = new ConfigurableOnnxSessionOptionsFactory(
            Options.Create(new OnnxHardwareOptions { ExecutionProvider = "OpenVINO", DeviceType = "NPU" }));
        var selectedNpu = ovNpu.CreateSelectedFactory().Should().BeOfType<OpenVinoSessionOptionsFactory>().Subject;
        selectedNpu.DeviceType.Should().Be("NPU");
    }

    [Fact]
    public void NpuProbe_WhenRequestedAndCounterDoesNotAdvance_ThrowsNamingLdLibraryPath()
    {
        var opts = new OnnxHardwareOptions { ExecutionProvider = "OpenVINO", DeviceType = "NPU" };
        Action act = () => NpuProbe.VerifyWarmup(
            opts,
            () => { },
            NullLogger.Instance,
            readCounter: () => 1000L);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*LD_LIBRARY_PATH*");
    }

    [Fact]
    public void NpuProbe_WhenRequestedAndCounterAdvances_Succeeds()
    {
        var opts = new OnnxHardwareOptions { ExecutionProvider = "OpenVINO", DeviceType = "NPU" };
        long counter = 1000L;
        NpuProbe.VerifyWarmup(
            opts,
            () => { counter += 3500L; },
            NullLogger.Instance,
            readCounter: () => counter);
    }

    [RequiresModelTheory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task GenerateEmbeddingAsync_ManyParallelCalls_NeverExceedMaxConcurrentInferences(int limit)
    {
        using var provider = new OnnxEmbeddingProvider(
            Options.Create(new EmbeddingOptions { MaxConcurrentInferences = limit }), CreateCpuFactory());

        var tasks = Enumerable.Range(0, 16)
            .Select(i => Task.Run(() => provider.GenerateEmbeddingAsync($"parallel request number {i} failed with a long error message")))
            .ToArray();
        await Task.WhenAll(tasks);

        provider.PeakConcurrentInferences.Should().BeInRange(1, limit);
        tasks.Should().OnlyContain(t => t.Result.Length == 384);
    }

    [Fact]
    public void Constructor_MaxConcurrentInferencesBelowOne_Throws()
    {
        Action act = () => _ = new OnnxEmbeddingProvider(
            Options.Create(new EmbeddingOptions { MaxConcurrentInferences = 0 }), CreateCpuFactory());

        act.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*MaxConcurrentInferences*");
    }
}
