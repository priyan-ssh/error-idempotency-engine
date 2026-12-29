namespace IdempotencyEngine.Domain.Constants;

public static class ValidationMessages
{
    public const string TextCannotBeNullOrWhitespace = "Text cannot be null or whitespace.";
    public const string EventIdCannotBeNullOrWhitespace = "EventId cannot be null or whitespace.";
    public const string KindCannotBeNullOrWhitespace = "Kind cannot be null or whitespace.";
    public const string DomainCannotBeNullOrWhitespace = "Domain cannot be null or whitespace.";
    public const string ContextCannotBeNull = "Context dictionary cannot be null.";
    public const string SolutionTextCannotBeNullOrWhitespace = "Solution text cannot be null or whitespace.";
    public const string KindIsRequired = "Kind is required.";
    public const string InvalidKind = "Kind must be one of: error, problem, decision.";
    public const string DomainIsRequired = "Domain is required.";
    public const string OriginIsRequired = "Origin is required.";
    public const string InvalidOrigin = "Origin must be one of: watcher, agent, human, dashboard.";
    public const string SamplesCollectionCannotBeNull = "Samples collection cannot be null.";
    public const string AtLeastOneSampleRequired = "At least one sample must be provided in the batch.";
    public const string TooManySamples = "At most 500 samples are allowed per batch.";
    public const string EventIdIsRequired = "EventId is required.";
    public const string RawTextIsRequired = "RawText is required.";
    public const string RawTextLengthExceeded = "RawText must be between 1 and 8192 characters.";
    public const string LookupTextTooLong = "Text must be at most 8192 characters.";
    public const string ContextTooLong = "Context must serialize to at most 8192 characters.";
    public const string SolutionTextTooLong = "Solution text must be at most 65536 characters.";
    public const string EventIdTooLong = "EventId must be at most 256 characters.";
    public const string BatchTooLarge = "Raw text and context in one batch must total at most 1048576 characters.";
    public const string RecordedByTooLong = "RecordedBy must be at most 256 characters.";
    public const string ReasonTooLong = "Reason must be at most 2048 characters.";
    public const string DescriptionTooLong = "Description must be at most 1024 characters.";
    public const string ShapeVersionTooLong = "ShapeVersion must be at most 32 characters.";
    public const string InvalidDomainName = "Domain must be lowercase letters, digits, hyphen or underscore, start with a letter or digit, and be at most 63 characters.";
    public const string InvalidShapeVersion = "ShapeVersion must be lowercase letters, digits, dot, hyphen or underscore, start with a letter or digit, and be at most 32 characters.";
    public const string ClientTagInvalid = "must be at most 128 characters with no control characters.";
    public const string NulNotAllowed = "must not contain NUL (\\u0000) characters.";
    public const string ContextHasNul = "Context keys and values must not contain NUL (\\u0000) characters.";
    public const string CollapsedCountOutOfRange = "CollapsedCount must be between 1 and 1000000000.";
}
