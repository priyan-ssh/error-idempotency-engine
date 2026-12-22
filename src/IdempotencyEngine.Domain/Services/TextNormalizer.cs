using System.Text.RegularExpressions;
using IdempotencyEngine.Domain.Constants;
using IdempotencyEngine.Domain.Interfaces;

namespace IdempotencyEngine.Domain.Services;

/// <summary>
/// Normalizes raw error/problem text into deterministic shape templates using compiled regex rules with timeouts.
/// </summary>
public class TextNormalizer : ITextNormalizer
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly (Regex Pattern, string Replacement, string Spec)[] Rules =
    {
        (new Regex(@"0x[0-9a-fA-F]+", RegexOptions.Compiled, RegexTimeout), "<MEMORY_ADDRESS>", @"0x[0-9a-fA-F]+ -> <MEMORY_ADDRESS>"),
        (new Regex(@"\b\d{4}-\d{2}-\d{2}(?:[tT ]\d{2}:\d{2}:\d{2}(?:\.\d+)?[zZ]?)?\b", RegexOptions.Compiled, RegexTimeout), "<TIMESTAMP>", "iso-timestamp -> <TIMESTAMP>"),
        (new Regex(@"\b\d{2}:\d{2}:\d{2}\b", RegexOptions.Compiled, RegexTimeout), "<TIMESTAMP>", "hms-timestamp -> <TIMESTAMP>"),
        (new Regex(@"\b\d{1,2}/\d{1,2}/\d{2,4}\b", RegexOptions.Compiled, RegexTimeout), "<TIMESTAMP>", "date-slash -> <TIMESTAMP>"),
        (new Regex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", RegexOptions.Compiled, RegexTimeout), "<UUID>", "uuid -> <UUID>"),
        (new Regex(@"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b", RegexOptions.Compiled, RegexTimeout), "<IP_ADDRESS>", "ipv4 -> <IP_ADDRESS>"),
        (new Regex(@"/dev/[a-zA-Z0-9_.-]+(?:/[a-zA-Z0-9_.-]+)*", RegexOptions.Compiled, RegexTimeout), "<DEV>", "/dev/* -> <DEV>"),
        (new Regex(@"/tmp/[^\s,;:'"")>\]]+", RegexOptions.Compiled, RegexTimeout), "<TMP>", "/tmp/* -> <TMP>"),
        (new Regex(@"/home/[a-zA-Z0-9._-]+", RegexOptions.Compiled, RegexTimeout), "/home/<USER>", "/home/* -> /home/<USER>"),
        (new Regex(@"\b(?=[0-9a-fA-F]{7,}\b)(?=[0-9a-fA-F]*[0-9])(?=[0-9a-fA-F]*[a-fA-F])[0-9a-fA-F]+\b", RegexOptions.Compiled, RegexTimeout), "<HEX>", "hex7+ -> <HEX>"),
        (new Regex(@"(?<!\b(?:code|status|errno|exit|signal|http|port)(?:\s+code)?[\s:=]+)(?<!\d\.)\b\d+\b(?!\.\d)", RegexOptions.Compiled, RegexTimeout), "<PROCESS_ID>", "standalone-int -> <PROCESS_ID>")
    };

    private readonly IHasher _hasher;
    public string RulesHash { get; }

    public TextNormalizer(IHasher? hasher = null)
    {
        _hasher = hasher ?? new Sha256Hasher();
        var serializedRules = string.Join('\n', Rules.Select(r => r.Spec));
        RulesHash = _hasher.ComputeSha256(serializedRules);
    }

    public string Normalize(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException(ValidationMessages.TextCannotBeNullOrWhitespace, nameof(text));
        }

        var normalized = text.Trim().ToLowerInvariant();
        foreach (var (pattern, replacement, _) in Rules)
        {
            normalized = pattern.Replace(normalized, replacement);
        }
        return normalized;
    }

    public string ComputeShapeHash(string text)
    {
        return _hasher.ComputeSha256(text);
    }
}
