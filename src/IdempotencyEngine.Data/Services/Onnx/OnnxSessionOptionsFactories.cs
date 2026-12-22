using System.Runtime.InteropServices;
using IdempotencyEngine.Data.Abstractions;
using IdempotencyEngine.Domain.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;

namespace IdempotencyEngine.Data.Services.Onnx;

internal static class OnnxNativeResolver
{
    private static int _initialized;

    public static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
            return;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var baseDir = AppContext.BaseDirectory;
            var nativeCandidates = new[]
            {
                Path.Combine(baseDir, "Runtimes", "linux-x64", "native"),
                Path.Combine(baseDir, "runtimes", "linux-x64", "native")
            };

            var nativeDir = nativeCandidates.FirstOrDefault(Directory.Exists) ?? nativeCandidates[0];

            if (Directory.Exists(nativeDir))
            {
                var preloadLibs = new[]
                {
                    "libtbb.so.12",
                    "libopenvino.so",
                    "libopenvino_intel_npu_compiler.so",
                    "libnpu_driver_compiler.so"
                };

                foreach (var lib in preloadLibs)
                {
                    var fullPath = Path.Combine(nativeDir, lib);
                    if (File.Exists(fullPath))
                    {
                        NativeLibrary.TryLoad(fullPath, out _);
                    }
                }
            }

            NativeLibrary.SetDllImportResolver(typeof(SessionOptions).Assembly, (libraryName, _, _) =>
            {
                if (libraryName == "onnxruntime" || libraryName == "onnxruntime.dll")
                {
                    var candidates = new[]
                    {
                        Path.Combine(nativeDir, "libonnxruntime.so"),
                        Path.Combine(baseDir, "libonnxruntime.so")
                    };

                    foreach (var path in candidates)
                    {
                        if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle))
                        {
                            return handle;
                        }
                    }
                }
                return IntPtr.Zero;
            });
        }
    }
}

/// <summary>
/// Default CPU execution provider factory using graph optimization level ALL.
/// </summary>
public class CpuSessionOptionsFactory : IOnnxSessionOptionsFactory
{
    private readonly int _intraOpThreads;

    public CpuSessionOptionsFactory(int intraOpThreads) => _intraOpThreads = intraOpThreads;

    public SessionOptions CreateOptions()
    {
        OnnxNativeResolver.EnsureInitialized();
        var options = new SessionOptions();
        options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
        options.IntraOpNumThreads = _intraOpThreads;
        return options;
    }
}

/// <summary>
/// Execution provider factory targeting OpenVINO acceleration (Intel NPU / CPU / GPU).
/// </summary>
public class OpenVinoSessionOptionsFactory : IOnnxSessionOptionsFactory
{
    private readonly string _deviceType;
    private readonly ILogger<OpenVinoSessionOptionsFactory> _logger;

    public string DeviceType => _deviceType;

    private readonly int _intraOpThreads;

    public OpenVinoSessionOptionsFactory(
        string deviceType = "CPU",
        ILogger<OpenVinoSessionOptionsFactory>? logger = null,
        int intraOpThreads = 1)
    {
        _intraOpThreads = intraOpThreads;
        _deviceType = string.IsNullOrWhiteSpace(deviceType) ? "CPU" : deviceType.Trim().ToUpperInvariant();
        _logger = logger ?? NullLogger<OpenVinoSessionOptionsFactory>.Instance;
    }

    public SessionOptions CreateOptions()
    {
        OnnxNativeResolver.EnsureInitialized();
        var options = new SessionOptions();
        options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
        options.IntraOpNumThreads = _intraOpThreads;

        if (string.Equals(_deviceType, "NPU", StringComparison.OrdinalIgnoreCase))
        {
            options.AddSessionConfigEntry("session.disable_cpu_ep_fallback", "1");
        }

        _logger.LogInformation("Initializing OpenVINO Execution Provider for device: {DeviceType}", _deviceType);
        options.AppendExecutionProvider_OpenVINO(_deviceType);
        return options;
    }
}

/// <summary>
/// Composite selector factory that instantiates the configured SessionOptions factory based on OnnxHardwareOptions.
/// </summary>
public class ConfigurableOnnxSessionOptionsFactory : IOnnxSessionOptionsFactory
{
    private readonly OnnxHardwareOptions _hardwareOptions;
    private readonly ILogger<ConfigurableOnnxSessionOptionsFactory> _logger;

    public ConfigurableOnnxSessionOptionsFactory(
        IOptions<OnnxHardwareOptions>? hardwareOptions,
        ILogger<ConfigurableOnnxSessionOptionsFactory>? logger = null)
    {
        _logger = logger ?? NullLogger<ConfigurableOnnxSessionOptionsFactory>.Instance;
        _hardwareOptions = hardwareOptions?.Value ?? new OnnxHardwareOptions();
    }

    public IOnnxSessionOptionsFactory CreateSelectedFactory()
    {
        var provider = _hardwareOptions.ExecutionProvider?.Trim().ToUpperInvariant() ?? "CPU";

        return provider switch
        {
            "CPU" => new CpuSessionOptionsFactory(_hardwareOptions.ResolveIntraOpThreads()),
            "NPU" => new OpenVinoSessionOptionsFactory("NPU", intraOpThreads: _hardwareOptions.ResolveIntraOpThreads()),
            "OPENVINO" => new OpenVinoSessionOptionsFactory(
                _hardwareOptions.DeviceType, intraOpThreads: _hardwareOptions.ResolveIntraOpThreads()),
            _ => throw new InvalidOperationException(
                $"Unknown OnnxHardwareOptions:ExecutionProvider '{_hardwareOptions.ExecutionProvider}'. Use CPU, NPU, or OpenVINO.")
        };
    }

    public SessionOptions CreateOptions()
    {
        var selected = CreateSelectedFactory();
        _logger.LogInformation(
            "Configuring ONNX execution provider: {Provider} (DeviceType: {DeviceType}, DeviceId: {DeviceId})",
            _hardwareOptions.ExecutionProvider,
            _hardwareOptions.DeviceType,
            _hardwareOptions.DeviceId);

        return selected.CreateOptions();
    }
}
