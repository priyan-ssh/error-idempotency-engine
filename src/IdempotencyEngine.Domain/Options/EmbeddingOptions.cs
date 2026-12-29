using System.ComponentModel.DataAnnotations;

namespace IdempotencyEngine.Domain.Options;

/// <summary>
/// Configuration options for the vector embedding model.
/// </summary>
public class EmbeddingOptions
{
    [Required]
    [MinLength(1)]
    public string ModelId { get; set; } = "all-MiniLM-L6-v2";

    [Range(1, 4096)]
    public int Dimensions { get; set; } = 384;

    [Required]
    [MinLength(1)]
    public string ModelPath { get; set; } = "Models/all-MiniLM-L6-v2.onnx";

    [Required]
    [MinLength(1)]
    public string VocabPath { get; set; } = "Models/vocab.txt";

    [Range(3, 512)]
    public int MaxTokens { get; set; } = 128;

    /// <summary>
    /// Most model passes per text. Input past this many windows is ignored (and logged), which bounds
    /// the cost of one request; 8 windows of 128 tokens cover about 1,000 tokens.
    /// </summary>
    [Range(1, 64)]
    public int MaxWindows { get; set; } = 8;

    /// <summary>
    /// Most model passes running at once across all requests. Each pass already uses up to
    /// OnnxHardwareOptions.IntraOpThreads threads, so more would only oversubscribe the CPU;
    /// further passes wait (and stop waiting when their request is cancelled).
    /// </summary>
    [Range(1, 64)]
    public int MaxConcurrentInferences { get; set; } = 2;
}
