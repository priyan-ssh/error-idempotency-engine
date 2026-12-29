namespace IdempotencyEngine.Domain.Constants;

public static class InputLimits
{
    /// <summary>Maximum characters of error, problem, or lookup text.</summary>
    public const int MaxTextLength = 8192;

    /// <summary>Maximum characters of the canonical context JSON.</summary>
    public const int MaxContextLength = 8192;

    /// <summary>Maximum characters of an ingest event id.</summary>
    public const int MaxEventIdLength = 256;

    /// <summary>Maximum characters of raw text plus canonical context across one ingest batch.</summary>
    public const int MaxBatchChars = 1_048_576;

    /// <summary>Maximum characters of a recorded solution.</summary>
    public const int MaxSolutionLength = 65536;

    /// <summary>Maximum characters of a domain name.</summary>
    public const int MaxDomainNameLength = 63;

    /// <summary>Maximum characters of a shape version.</summary>
    public const int MaxShapeVersionLength = 32;

    /// <summary>Maximum characters of a client batch id or rules hash.</summary>
    public const int MaxClientTagLength = 128;

    /// <summary>Maximum collapsed_count of one sample. Counters also saturate in SQL, so they can never overflow.</summary>
    public const long MaxCollapsedCount = 1_000_000_000;
}
