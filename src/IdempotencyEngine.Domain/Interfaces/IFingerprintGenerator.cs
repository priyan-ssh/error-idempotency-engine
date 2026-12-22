namespace IdempotencyEngine.Domain.Interfaces;

public interface IFingerprintGenerator
{
    /// <summary>
    /// Computes the canonical sorted JSON string (with scalars normalized to invariant strings)
    /// and its lowercase hexadecimal SHA256 fingerprint hash.
    /// </summary>
    (string Canonical, string Fingerprint) ComputeCanonicalAndFingerprint(IDictionary<string, object>? context);

    /// <summary>
    /// Computes a deterministic SHA256 fingerprint for the given context dictionary.
    /// </summary>
    string ComputeContextFingerprint(IDictionary<string, object>? context);
}
