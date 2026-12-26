using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL;

namespace Accounts.Infrastructure.Persistence;

/// <summary>
/// Npgsql's retrying strategy (3 retries, at most 5 s apart) for transient failures, except a lock timeout
/// (<c>55P03 lock_not_available</c>). Npgsql counts that as transient, but here it means another request holds the
/// workspace's ledger row: retrying would wait <c>lock_timeout</c> again each time (about 44 s in all), so the
/// request answers 503 <c>busy</c> after one wait instead.
/// </summary>
public sealed class AccountsExecutionStrategy : NpgsqlRetryingExecutionStrategy
{
    public const string LockNotAvailable = "55P03";

    public AccountsExecutionStrategy(ExecutionStrategyDependencies dependencies)
        : base(dependencies, maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(5), errorCodesToAdd: null)
    {
    }

    protected override bool ShouldRetryOn(Exception? exception) =>
        !IsLockTimeout(exception) && base.ShouldRetryOn(exception);

    public static bool IsLockTimeout(Exception? exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is PostgresException { SqlState: LockNotAvailable })
                return true;
        }
        return false;
    }
}
