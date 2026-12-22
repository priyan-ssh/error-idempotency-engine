namespace IdempotencyEngine.Domain.Interfaces;

public interface ITextNormalizer
{
    /// <summary>
    /// Deterministic SHA-256 hash of the active canonicalization rule set (§4.3 drift check).
    /// </summary>
    string RulesHash { get; }

    /// <summary>
    /// Converts raw error text into a standard template (shape_template).
    /// </summary>
    string Normalize(string text);

    /// <summary>
    /// Computes a deterministic SHA256 hash of the normalized text returning a 64-character lowercase hex string.
    /// </summary>
    string ComputeShapeHash(string text);
}
