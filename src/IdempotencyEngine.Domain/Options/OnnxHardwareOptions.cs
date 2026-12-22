using System.ComponentModel.DataAnnotations;

namespace IdempotencyEngine.Domain.Options;

/// <summary>
/// Hardware execution configuration options for ONNX Runtime.
/// </summary>
public class OnnxHardwareOptions
{
    [Required]
    [MinLength(1)]
    public string ExecutionProvider { get; set; } = "CPU";

    [Required]
    [MinLength(1)]
    public string DeviceType { get; set; } = "CPU";

    /// <summary>
    /// Threads per inference on the CPU. 0 picks the number of usable CPUs, up to 8.
    /// ONNX Runtime's own default counts physical cores even when the process may use fewer
    /// (CPU affinity, container limits), and the extra threads slow inference many times over.
    /// </summary>
    [Range(0, 256)]
    public int IntraOpThreads { get; set; }

    public int ResolveIntraOpThreads() =>
        IntraOpThreads > 0 ? IntraOpThreads : Math.Min(Environment.ProcessorCount, 8);

    [Range(0, 16)]
    public int DeviceId { get; set; } = 0;
}
