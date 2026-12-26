namespace Accounts.Application.Abstractions;

/// <summary>
/// Lets one process at a time run a background job when the API runs with several replicas (a PostgreSQL
/// advisory lock in production).
/// </summary>
public interface IWorkerLease
{
    /// <returns>A handle that releases the lease when disposed, or null when another process holds it.</returns>
    Task<IAsyncDisposable?> TryAcquireAsync(string name, CancellationToken cancellationToken);
}
