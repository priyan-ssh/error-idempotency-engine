using IdempotencyEngine.Domain.Options;
using Microsoft.Extensions.Logging;

namespace IdempotencyEngine.Data.Services.Onnx;

/// <summary>
/// Verifies at startup that when OpenVINO NPU is requested, the Linux Intel NPU busy-time sysfs counter
/// actually advances during warm-up (preventing silent CPU fallback).
/// </summary>
public static class NpuProbe
{
    public const string DefaultSysfsBusyTimePath = "/sys/class/accel/accel0/device/npu_busy_time_us";

    public static bool IsNpuRequested(OnnxHardwareOptions options)
    {
        var ep = options.ExecutionProvider?.Trim().ToUpperInvariant() ?? "CPU";
        var dt = options.DeviceType?.Trim().ToUpperInvariant() ?? "CPU";

        return ep == "NPU" || (ep == "OPENVINO" && dt == "NPU");
    }

    public static long? TryReadBusyTimeUs(string sysfsPath = DefaultSysfsBusyTimePath)
    {
        if (!File.Exists(sysfsPath))
        {
            return null;
        }

        var content = File.ReadAllText(sysfsPath).Trim();
        return long.TryParse(content, out var value) ? value : null;
    }

    public static void VerifyWarmup(
        OnnxHardwareOptions options,
        Action runWarmup,
        ILogger logger,
        Func<long?>? readCounter = null)
    {
        var counterReader = readCounter ?? (() => TryReadBusyTimeUs());

        if (!IsNpuRequested(options))
        {
            runWarmup();
            logger.LogInformation(
                "Embedding warm-up completed on configured provider={ExecutionProvider}, device={DeviceType}.",
                options.ExecutionProvider,
                options.DeviceType);
            return;
        }

        var before = counterReader();
        try
        {
            runWarmup();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "OpenVINO NPU execution failed during warm-up. " +
                "Ensure LD_LIBRARY_PATH includes Runtimes/linux-x64/native (use scripts/run-api.sh).",
                ex);
        }
        var after = counterReader();

        if (!before.HasValue || !after.HasValue)
        {
            logger.LogWarning(
                "NPU busy counter ({SysfsPath}) is unavailable; OpenVINO NPU execution is unverified.",
                DefaultSysfsBusyTimePath);
            return;
        }

        var delta = after.Value - before.Value;
        if (delta <= 0)
        {
            throw new InvalidOperationException(
                $"OpenVINO NPU execution was requested, but npu_busy_time_us did not advance during warm-up (before={before.Value}, after={after.Value}). " +
                "Ensure LD_LIBRARY_PATH includes Runtimes/linux-x64/native (use scripts/run-api.sh).");
        }

        logger.LogInformation(
            "Embedding warm-up verified on hardware NPU (npu_busy_time_us delta={DeltaUs}us).",
            delta);
    }
}
