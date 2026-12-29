namespace IdempotencyEngine.Domain.Constants;

/// <summary>
/// Checks shared by every entry point, so bad input is rejected before anything is written.
/// </summary>
public static class InputGuards
{
    /// <summary>PostgreSQL rejects NUL in text and jsonb, so it must be caught before any write.</summary>
    public static bool HasNul(string? value) => value is not null && value.Contains('\0');
}
