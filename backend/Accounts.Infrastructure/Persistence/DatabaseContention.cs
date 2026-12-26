using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Accounts.Infrastructure.Persistence;

/// <summary>
/// Whether a failed request lost to other requests for the same rows, after the row locks and retries: an optimistic
/// concurrency conflict, or PostgreSQL's lock timeout (55P03), serialization failure (40001) or deadlock (40P01).
/// The API answers it with 503 <c>busy</c>.
/// </summary>
public static class DatabaseContention
{
    public static bool Is(Exception? exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is DbUpdateConcurrencyException or PostgresException
                { SqlState: AccountsExecutionStrategy.LockNotAvailable or PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected })
                return true;
        }
        return false;
    }
}
