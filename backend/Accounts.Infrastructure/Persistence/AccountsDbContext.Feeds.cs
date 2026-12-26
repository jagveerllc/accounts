using Accounts.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Infrastructure.Persistence;

public sealed partial class AccountsDbContext
{
    /// <summary>
    /// Gives a feed's new entries their IDs, in commit order: the table stays locked until this transaction commits.
    /// A sequence alone can commit out of order, letting a reader skip a late transaction with a smaller ID.
    /// </summary>
    /// <param name="isRepeat">Whether an entry is recorded already and must not be saved again.</param>
    private async Task AssignFeedIdsAsync<TEvent>(CancellationToken cancellationToken, Func<TEvent, Task<bool>>? isRepeat = null)
        where TEvent : class, IFeedEvent
    {
        var pending = ChangeTracker.Entries<TEvent>().Where(e => e.State == EntityState.Added).ToArray();
        if (pending.Length == 0)
            return;
        await LockFeedAsync<TEvent>(cancellationToken);
        var last = await Set<TEvent>().AsNoTracking().MaxAsync(e => (long?)e.Id, cancellationToken) ?? 0;
        foreach (var entry in pending)
        {
            if (isRepeat is not null && await isRepeat(entry.Entity))
                entry.State = EntityState.Detached;
            else
                entry.Entity.AssignId(++last);
        }
    }

    /// <summary>
    /// Keeps other writers out of a feed's table until this transaction commits, so that IDs are in commit order. Enough on
    /// its own for a feed whose entries can be deleted: the database gives those their IDs, and never the same one twice.
    /// </summary>
    private async Task LockFeedAsync<TEvent>(CancellationToken cancellationToken) where TEvent : class
    {
        if (!Database.IsNpgsql())
            return;
        var table = Model.FindEntityType(typeof(TEvent))!.GetTableName();
#pragma warning disable EF1003 // The model's own table name, never input.
        await Database.ExecuteSqlRawAsync("LOCK TABLE \"" + table + "\" IN EXCLUSIVE MODE", cancellationToken);
#pragma warning restore EF1003
    }
}
