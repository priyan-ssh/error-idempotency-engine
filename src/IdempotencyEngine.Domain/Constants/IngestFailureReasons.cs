namespace IdempotencyEngine.Domain.Constants;

/// <summary>
/// Reasons reported on a sample whose outcome is "failed". Retrying the same sample is always safe:
/// event ids make a resend of an already-stored sample come back as "duplicate".
/// </summary>
public static class IngestFailureReasons
{
    public const string FailedOutcome = "failed";

    /// <summary>The shape's advisory lock stayed busy for the whole lock budget. Retryable.</summary>
    public const string LockTimeout = "lock_timeout";

    /// <summary>A transient database error: connection loss, timeout, or deadlock retries used up. Retryable.</summary>
    public const string DatabaseUnavailable = "database_unavailable";

    /// <summary>Anything else, such as a bug or an embedding failure. Not retryable; see the server log.</summary>
    public const string InternalError = "internal_error";
}
