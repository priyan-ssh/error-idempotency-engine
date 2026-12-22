using System.Security.Cryptography;
using System.Text;
using IdempotencyEngine.Domain.Interfaces;

namespace IdempotencyEngine.Tests.Mocks;

/// <summary>
/// Fast, cross-process deterministic mock embedding provider for tests without ONNX binaries.
/// Distinct inputs produce near-orthogonal unit vectors (cosine distance ~ 1.0).
/// </summary>
public class MockEmbeddingProvider : IEmbeddingProvider
{
    public string ModelName { get; }
    public int Dimensions { get; }

    public MockEmbeddingProvider(string modelName = "all-MiniLM-L6-v2", int dimensions = 384)
    {
        ModelName = modelName;
        Dimensions = dimensions;
    }

    public Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(CreateDeterministicVector(text));
    }

    public Task<float[][]> GenerateBatchEmbeddingsAsync(IEnumerable<string> texts, CancellationToken cancellationToken = default)
    {
        var results = texts.Select(CreateDeterministicVector).ToArray();
        return Task.FromResult(results);
    }

    private float[] CreateDeterministicVector(string text)
    {
        var vector = new float[Dimensions];
        if (string.IsNullOrWhiteSpace(text))
        {
            return vector;
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        uint state = BitConverter.ToUInt32(digest, 0) ^ BitConverter.ToUInt32(digest, 4);
        if (state == 0) state = 0x9E3779B9u;

        float normInv = 1.0f / MathF.Sqrt(Dimensions);
        for (int i = 0; i < Dimensions; i++)
        {
            // Xorshift32
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            vector[i] = ((state & 1u) == 0u ? 1.0f : -1.0f) * normInv;
        }

        return vector;
    }
}
