namespace IdempotencyEngine.Domain.Interfaces;

/// <summary>
/// Infrastructure contract for executing operations within a transaction context.
/// </summary>
public interface ITransactionHelper
{
    Task<T> ExecuteInTransactionAsync<T>(
        Func<IIngestionTransactionContext, Task<T>> action,
        CancellationToken ct = default);
}
