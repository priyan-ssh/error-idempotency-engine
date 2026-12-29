using System.Collections;
using System.Globalization;
using System.Text.Json;
using IdempotencyEngine.Domain.Constants;
using IdempotencyEngine.Domain.Exceptions;
using IdempotencyEngine.Domain.Interfaces;

namespace IdempotencyEngine.Domain.Services;

/// <summary>
/// Generates a deterministic canonical JSON representation (sorted keys, scalars normalized to invariant strings)
/// and its SHA-256 fingerprint hash.
/// </summary>
public class FingerprintGenerator : IFingerprintGenerator
{
    private readonly IHasher _hasher;

    public FingerprintGenerator(IHasher? hasher = null)
    {
        _hasher = hasher ?? new Sha256Hasher();
    }

    public (string Canonical, string Fingerprint) ComputeCanonicalAndFingerprint(IDictionary<string, object>? context)
    {
        if (context == null || context.Count == 0)
        {
            const string empty = "{}";
            return (empty, _hasher.ComputeSha256(empty));
        }

        var canonicalObj = CanonicalizeValue(context);
        var canonicalJson = JsonSerializer.Serialize(canonicalObj);
        return (canonicalJson, _hasher.ComputeSha256(canonicalJson));
    }

    public string ComputeContextFingerprint(IDictionary<string, object>? context)
    {
        return ComputeCanonicalAndFingerprint(context).Fingerprint;
    }

    private static object? CanonicalizeValue(object? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value is JsonElement element)
        {
            return element.ValueKind switch
            {
                JsonValueKind.Object => CanonicalizeJsonObject(element),
                JsonValueKind.Array => CanonicalizeJsonArray(element),
                JsonValueKind.String => RejectNul(element.GetString()),
                JsonValueKind.Number => element.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => element.GetRawText()
            };
        }

        if (value is IDictionary dict)
        {
            var sorted = new SortedDictionary<string, object?>(StringComparer.Ordinal);
            foreach (DictionaryEntry entry in dict)
            {
                var key = RejectNul(entry.Key?.ToString() ?? string.Empty)!;
                sorted[key] = CanonicalizeValue(entry.Value);
            }
            return sorted;
        }

        if (value is string s)
        {
            return RejectNul(s);
        }

        if (value is IEnumerable enumerable)
        {
            var list = new List<object?>();
            foreach (var item in enumerable)
            {
                list.Add(CanonicalizeValue(item));
            }
            return list;
        }

        if (value is bool b)
        {
            return b ? "true" : "false";
        }

        if (value is IFormattable formattable)
        {
            return formattable.ToString(null, CultureInfo.InvariantCulture);
        }

        return value.ToString();
    }

    // Checked on decoded strings: the serializer escapes NUL as \u0000, which a text search can't tell apart from a literal backslash.
    private static string? RejectNul(string? value) =>
        InputGuards.HasNul(value) ? throw new DomainValidationException(ValidationMessages.ContextHasNul) : value;

    private static SortedDictionary<string, object?> CanonicalizeJsonObject(JsonElement element)
    {
        var sorted = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
        {
            sorted[RejectNul(prop.Name)!] = CanonicalizeValue(prop.Value);
        }
        return sorted;
    }

    private static List<object?> CanonicalizeJsonArray(JsonElement element)
    {
        var list = new List<object?>();
        foreach (var item in element.EnumerateArray())
        {
            list.Add(CanonicalizeValue(item));
        }
        return list;
    }
}
