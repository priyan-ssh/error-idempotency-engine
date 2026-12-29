namespace IdempotencyEngine.Domain.Exceptions;

/// <summary>
/// Exception thrown when a requested resource does not exist (HTTP 404).
/// </summary>
public class ResourceNotFoundException : Exception
{
    public ResourceNotFoundException(string message)
        : base(message)
    {
    }
}
