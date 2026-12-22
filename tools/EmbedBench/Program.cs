using System.Diagnostics;
using IdempotencyEngine.Data.Services.Onnx;
using IdempotencyEngine.Domain.Options;
using Microsoft.Extensions.Options;

var device = args.Length > 0 ? args[0].ToUpperInvariant() : "CPU";
var count = args.Length > 1 && int.TryParse(args[1], out var n) ? n : 1000;

var hwOptions = device == "NPU"
    ? new OnnxHardwareOptions { ExecutionProvider = "OpenVINO", DeviceType = "NPU" }
    : new OnnxHardwareOptions { ExecutionProvider = "CPU", DeviceType = "CPU" };

var embOptions = Options.Create(new EmbeddingOptions());
var factory = new ConfigurableOnnxSessionOptionsFactory(Options.Create(hwOptions));
using var provider = new OnnxEmbeddingProvider(embOptions, factory);

// Generate 1000 deterministic canonical context strings
var corpus = Enumerable.Range(0, count)
    .Select(i => $"{{\"host\":\"node-{i % 16:D2}\",\"port\":\"{5400 + (i % 50)}\",\"service\":\"worker-{i % 8}\",\"seq\":\"{i}\"}}")
    .ToArray();

// Warm-up (excluded from measurements)
for (int w = 0; w < 5; w++)
{
    await provider.GenerateEmbeddingAsync(corpus[w]);
}

long? busyBefore = device == "NPU" ? NpuProbe.TryReadBusyTimeUs() : null;
var latenciesMs = new double[count];
var totalSw = Stopwatch.StartNew();

for (int i = 0; i < count; i++)
{
    var sw = Stopwatch.StartNew();
    await provider.GenerateEmbeddingAsync(corpus[i]);
    sw.Stop();
    latenciesMs[i] = sw.Elapsed.TotalMilliseconds;
}

totalSw.Stop();
long? busyAfter = device == "NPU" ? NpuProbe.TryReadBusyTimeUs() : null;

Array.Sort(latenciesMs);
double p50 = latenciesMs[(int)(count * 0.50)];
double p95 = latenciesMs[(int)(count * 0.95)];
double totalSec = totalSw.Elapsed.TotalSeconds;
double throughput = count / totalSec;
string busyDelta = (busyBefore.HasValue && busyAfter.HasValue)
    ? $"{busyAfter.Value - busyBefore.Value} us"
    : "unverified";

Console.WriteLine($"Device={device} | N={count} | Total={totalSec:F2}s | Throughput={throughput:F1} vec/s | p50={p50:F2}ms | p95={p95:F2}ms | npu_busy_delta={busyDelta}");
