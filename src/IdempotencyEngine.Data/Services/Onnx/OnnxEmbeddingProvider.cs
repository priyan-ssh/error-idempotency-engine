using IdempotencyEngine.Data.Abstractions;
using IdempotencyEngine.Domain.Interfaces;
using IdempotencyEngine.Domain.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace IdempotencyEngine.Data.Services.Onnx;

/// <summary>
/// Embedding provider using real BERT WordPiece tokenization, fixed 128-token padding,
/// mask-weighted mean pooling over last_hidden_state, and L2 normalization.
/// Fails fast on missing model/vocab, empty text, or inference errors.
/// </summary>
public class OnnxEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    private const int ClsTokenId = 101;
    private const int SepTokenId = 102;

    private readonly EmbeddingOptions _options;
    private readonly InferenceSession _session;
    private readonly BertTokenizer _tokenizer;
    private readonly ILogger<OnnxEmbeddingProvider> _logger;
    private readonly SemaphoreSlim _inferenceGate;
    private int _activeInferences;
    private int _peakConcurrentInferences;

    /// <summary>Highest number of model passes seen running at once; for tests.</summary>
    internal int PeakConcurrentInferences => Volatile.Read(ref _peakConcurrentInferences);

    public OnnxEmbeddingProvider(
        IOptions<EmbeddingOptions> options,
        IOnnxSessionOptionsFactory sessionOptionsFactory,
        ILogger<OnnxEmbeddingProvider>? logger = null)
    {
        _options = options?.Value ?? new EmbeddingOptions();
        var factory = sessionOptionsFactory ?? throw new ArgumentNullException(nameof(sessionOptionsFactory));
        _logger = logger ?? NullLogger<OnnxEmbeddingProvider>.Instance;

        if (_options.MaxTokens < 3)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxTokens must be at least 3.");
        }

        if (_options.MaxConcurrentInferences < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrentInferences must be at least 1.");
        }

        _inferenceGate = new SemaphoreSlim(_options.MaxConcurrentInferences, _options.MaxConcurrentInferences);

        var resolvedModelPath = ResolveAssetPath(_options.ModelPath, "Models");
        if (!File.Exists(resolvedModelPath))
        {
            throw new FileNotFoundException($"ONNX model file not found at '{resolvedModelPath}'.", resolvedModelPath);
        }

        var resolvedVocabPath = ResolveAssetPath(_options.VocabPath, "Models");
        if (!File.Exists(resolvedVocabPath))
        {
            throw new FileNotFoundException($"WordPiece vocab file not found at '{resolvedVocabPath}'.", resolvedVocabPath);
        }

        _logger.LogInformation(
            "Loading ONNX model '{ModelPath}' and vocab '{VocabPath}' (ModelId={ModelId}, MaxTokens={MaxTokens}).",
            resolvedModelPath,
            resolvedVocabPath,
            _options.ModelId,
            _options.MaxTokens);

        _tokenizer = BertTokenizer.Create(resolvedVocabPath, new BertOptions
        {
            LowerCaseBeforeTokenization = true,
            ApplyBasicTokenization = true,
            SplitOnSpecialTokens = true
        });

        var sessionOptions = factory.CreateOptions();
        _session = new InferenceSession(resolvedModelPath, sessionOptions);
        _logger.LogInformation("ONNX inference session successfully initialized.");
    }

    private static string ResolveAssetPath(string assetPath, string defaultSubdir)
    {
        if (File.Exists(assetPath) || Path.IsPathRooted(assetPath))
        {
            return assetPath;
        }

        var baseDir = AppContext.BaseDirectory;
        var fileName = Path.GetFileName(assetPath);
        var candidates = new[]
        {
            Path.Combine(baseDir, assetPath),
            Path.Combine(baseDir, defaultSubdir, fileName),
            Path.Combine(baseDir, defaultSubdir.ToLowerInvariant(), fileName)
        };

        return candidates.FirstOrDefault(File.Exists) ?? Path.Combine(baseDir, assetPath);
    }

    public string ModelName => _options.ModelId;
    public int Dimensions => _options.Dimensions;

    public async Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Input text for embedding cannot be null or whitespace.", nameof(text));
        }

        return await RunGatedInferenceAsync(text, cancellationToken).ConfigureAwait(false);
    }

    public async Task<float[][]> GenerateBatchEmbeddingsAsync(IEnumerable<string> texts, CancellationToken cancellationToken = default)
    {
        if (texts is null)
        {
            throw new ArgumentNullException(nameof(texts));
        }

        var list = texts.ToList();
        var results = new float[list.Count][];

        for (int i = 0; i < list.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(list[i]))
            {
                throw new ArgumentException($"Batch input at index {i} cannot be null or whitespace.", nameof(texts));
            }
            results[i] = await RunGatedInferenceAsync(list[i], cancellationToken).ConfigureAwait(false);
        }

        return results;
    }

    // The gate is taken per text, not per batch, so one large batch cannot hold every slot while other requests wait.
    private async Task<float[]> RunGatedInferenceAsync(string text, CancellationToken cancellationToken)
    {
        await _inferenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var active = Interlocked.Increment(ref _activeInferences);
            int peak;
            while (active > (peak = Volatile.Read(ref _peakConcurrentInferences)) &&
                   Interlocked.CompareExchange(ref _peakConcurrentInferences, active, peak) != peak)
            {
            }

            return RunInference(text);
        }
        finally
        {
            Interlocked.Decrement(ref _activeInferences);
            _inferenceGate.Release();
        }
    }

    private float[] RunInference(string text)
    {
        int maxContentTokens = _options.MaxTokens - 2;
        var rawIds = _tokenizer.EncodeToIds(text, addSpecialTokens: false);

        // Long input is split into consecutive windows so every token contributes;
        // truncating would give texts that differ only near the end identical vectors.
        var pooled = new float[_options.Dimensions];
        float maskSum = 0f;
        int offset = 0;
        int windows = 0;

        do
        {
            int contentLen = Math.Min(rawIds.Count - offset, maxContentTokens);
            maskSum += AccumulateWindow(rawIds, offset, contentLen, pooled);
            offset += contentLen;
            windows++;
        }
        while (offset < rawIds.Count && windows < _options.MaxWindows);

        if (offset < rawIds.Count)
        {
            _logger.LogWarning(
                "Input tokenized to {TokenCount} WordPiece tokens; only the first {Windows} windows ({Used} tokens) were embedded (MaxWindows).",
                rawIds.Count,
                windows,
                offset);
        }

        for (int d = 0; d < pooled.Length; d++)
        {
            pooled[d] /= maskSum;
        }

        NormalizeL2(pooled);
        return pooled;
    }

    /// <summary>
    /// Runs one fixed-length window, adds its token vectors to <paramref name="sum"/>,
    /// and returns the number of tokens added.
    /// </summary>
    private int AccumulateWindow(IReadOnlyList<int> rawIds, int offset, int contentLen, float[] sum)
    {
        int seqLen = _options.MaxTokens;
        var inputIds = new long[seqLen];
        var attentionMask = new long[seqLen];
        var tokenTypeIds = new long[seqLen];

        inputIds[0] = ClsTokenId;
        attentionMask[0] = 1;

        for (int i = 0; i < contentLen; i++)
        {
            inputIds[i + 1] = rawIds[offset + i];
            attentionMask[i + 1] = 1;
        }

        inputIds[contentLen + 1] = SepTokenId;
        attentionMask[contentLen + 1] = 1;

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(inputIds, new[] { 1, seqLen })),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(attentionMask, new[] { 1, seqLen })),
            NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(tokenTypeIds, new[] { 1, seqLen }))
        };

        using var results = _session.Run(inputs);
        var outputTensor = results.First(r => r.Name == "last_hidden_state").AsTensor<float>();

        int tokens = contentLen + 2;
        for (int t = 0; t < tokens; t++)
        {
            for (int d = 0; d < sum.Length; d++)
            {
                sum[d] += outputTensor[0, t, d];
            }
        }

        return tokens;
    }

    private static void NormalizeL2(float[] vector)
    {
        double sum = 0d;
        for (int i = 0; i < vector.Length; i++)
        {
            sum += (double)vector[i] * vector[i];
        }

        double norm = Math.Sqrt(sum);
        if (norm <= 1e-12)
        {
            throw new InvalidOperationException("Computed embedding has near-zero norm.");
        }

        for (int i = 0; i < vector.Length; i++)
        {
            vector[i] = (float)(vector[i] / norm);
        }
    }

    public void Dispose()
    {
        _session.Dispose();
        _inferenceGate.Dispose();
    }
}
