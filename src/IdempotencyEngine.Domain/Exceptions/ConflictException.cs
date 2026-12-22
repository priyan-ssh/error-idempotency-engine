namespace IdempotencyEngine.Domain.Exceptions;

/// <summary>
/// Exception thrown on optimistic concurrency or uniqueness conflicts (HTTP 409).
/// </summary>
public class ConflictException : Exception
{
    public Guid? CurrentId { get; }

    public ConflictException(string message, Guid? currentId = null)
        : base(message)
    {
        CurrentId = currentId;
    }
}
