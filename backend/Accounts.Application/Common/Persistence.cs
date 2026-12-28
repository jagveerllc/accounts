using Accounts.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Common;

/// <summary>Retries for optimistic concurrency and unique-key races.</summary>
public static class Persistence
{
    public const int MaxAttempts = 5;

    /// <summary>
    /// Runs <paramref name="operation"/> and retries it from fresh state (tracked entities cleared) when the save
    /// loses a race: a concurrency token changed, or a unique key was inserted by someone else first. The
    /// operation must re-read everything it decides on.
    /// </summary>
    public static async Task<T> RetryOnConflictAsync<T>(
        this IAccountsDbContext db, Func<int, Task<T>> operation, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation(attempt);
            }
            catch (DbUpdateException ex) when (attempt < MaxAttempts &&
                                               (ex is DbUpdateConcurrencyException || IsUniqueViolation(ex)))
            {
                db.ClearChanges();
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(5, 25) * attempt), cancellationToken);
            }
        }
    }

    /// <summary>
    /// <see cref="RetryOnConflictAsync"/> with the whole operation in one transaction, so that a lock it takes holds until its
    /// changes are saved. It starts from fresh state each time, also after a lost connection.
    /// </summary>
    public static Task<T> RetryTransactionAsync<T>(
        this IAccountsDbContext db, Func<int, CancellationToken, Task<T>> operation, CancellationToken cancellationToken) =>
        db.RetryOnConflictAsync(attempt => db.InTransactionAsync(ct =>
        {
            db.ClearChanges();
            return operation(attempt, ct);
        }, cancellationToken), cancellationToken);

    /// <summary>
    /// True when the save failed on a unique index or primary key (PostgreSQL 23505, SQLite constraint
    /// UNIQUE/PRIMARY KEY). Checked by shape so this layer needs no database driver.
    /// </summary>
    public static bool IsUniqueViolation(DbUpdateException exception)
    {
        for (var inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            var sqlState = inner.GetType().GetProperty("SqlState")?.GetValue(inner) as string;
            if (sqlState == "23505")
                return true;
            if (inner.Message.Contains("UNIQUE constraint failed", StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
