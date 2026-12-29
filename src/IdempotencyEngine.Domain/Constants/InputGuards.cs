using System.Text.RegularExpressions;

namespace IdempotencyEngine.Domain.Constants;

/// <summary>
/// Checks shared by every entry point, so bad input is rejected before anything is written or logged.
/// </summary>
public static class InputGuards
{
    // \z, not $: in .NET, $ also matches before a trailing newline, so "abc\n" would pass.
    private static readonly Regex DomainNameRegex = new(
        @"^[a-z0-9][a-z0-9_-]{0,62}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    private static readonly Regex ShapeVersionRegex = new(
        @"^[a-z0-9][a-z0-9._-]{0,31}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    /// <summary>PostgreSQL rejects NUL in text and jsonb, so it must be caught before any write.</summary>
    public static bool HasNul(string? value) => value is not null && value.Contains('\0');

    /// <summary>Control characters (NUL, newline, escape codes) in an identifier could forge log lines.</summary>
    public static bool HasControlChars(string? value) => value is not null && value.Any(char.IsControl);

    /// <summary>Lowercase letters, digits, hyphen and underscore; starts with a letter or digit; at most 63 characters.</summary>
    public static bool IsValidDomainName(string? value) => value is not null && DomainNameRegex.IsMatch(value);

    /// <summary>Lowercase letters, digits, dot, hyphen and underscore; starts with a letter or digit; at most 32 characters.</summary>
    public static bool IsValidShapeVersion(string? value) => value is not null && ShapeVersionRegex.IsMatch(value);
}
