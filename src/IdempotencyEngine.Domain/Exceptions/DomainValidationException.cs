namespace IdempotencyEngine.Domain.Exceptions;

/// <summary>
/// Exception thrown when an incoming request fails domain-level validation rules.
/// </summary>
public class DomainValidationException : Exception
{
    public IReadOnlyList<string> Errors { get; }

    public DomainValidationException(string message)
        : base(message)
    {
        Errors = new[] { message };
    }

    public DomainValidationException(IReadOnlyList<string> errors)
        : base(errors.Count > 0 ? string.Join("; ", errors) : "Validation failed.")
    {
        Errors = errors;
    }
}
