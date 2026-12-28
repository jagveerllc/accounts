using Accounts.Application.Abstractions;
using Accounts.Application.Usage;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Usage;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Accounts.Infrastructure.Persistence;

public sealed partial class AccountsDbContext
{
    public async Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        if (Database.CurrentTransaction is not null)
            return await work(cancellationToken);
        return await Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var transaction = await Database.BeginTransactionAsync(ct);
            var result = await work(ct);
            await CommitAsync(transaction, ct);
            return result;
        }, cancellationToken);
    }

    /// <summary>Commits, and wakes the claim sync worker for what was queued: it couldn't see that before.</summary>
    private async Task CommitAsync(IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        await transaction.CommitAsync(cancellationToken);
        if (_queuedInTransaction)
            _signal?.Wake();
        _queuedInTransaction = false;
    }

    public async Task LockLiveAccountAsync(string accountId, CancellationToken cancellationToken)
    {
        if (!await LockAccountAsync(accountId, cancellationToken))
            throw DomainException.Forbidden("account-deleted", "The account no longer exists.");
    }

    public async Task<bool> LockAccountAsync(string accountId, CancellationToken cancellationToken)
    {
        if (Database.CurrentTransaction is null)
            throw new InvalidOperationException("An account lock needs a transaction.");
        var account = Database.IsNpgsql()
            ? Accounts.FromSqlInterpolated($"""SELECT * FROM "Accounts" WHERE "Id" = {accountId} FOR UPDATE""")
            : Accounts.Where(a => a.Id == accountId);
        return await account.AsNoTracking().SingleOrDefaultAsync(cancellationToken) is { IsDeleted: false };
    }

    public Task<bool> HasOpenCreatorMembershipAsync(string accountId, CancellationToken cancellationToken)
    {
        // The marketplace journal exists only in PostgreSQL. Read it even when new orders
        // or the marketplace API are disabled, using the deletion transaction if present.
        if (!Database.IsNpgsql()) return Task.FromResult(false);
        return Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM market_orders o
                WHERE (o.buyer={accountId} OR o.seller={accountId}) AND (
                    -- A paid one-time order stays open for access. Only an unresolved checkout
                    -- or a recurring membership keeps either party from leaving.
                    (NOT o.closed AND (o.kind IN ('monthly','yearly') OR
                        NOT EXISTS (SELECT FROM market_payments p WHERE p.order_id=o.id)))
                    OR (o.seller={accountId} AND EXISTS (
                        SELECT FROM market_payments p WHERE p.order_id=o.id
                        AND (p.payable<>p.transferred+p.written_off OR p.review OR p.pending OR
                            EXISTS (SELECT FROM market_moves m WHERE m.charge=p.charge AND m.provider_id IS NULL))))
                )
            ) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    public void ClearChanges()
    {
        ChangeTracker.Clear();
        _workspacesToSync.Clear();
        _notified.Clear();
        _queuedInTransaction = false;
    }

    /// <summary>How long a ledger operation waits for another one on the same workspace before giving up (503 busy).</summary>
    public const int LedgerLockTimeoutMilliseconds = 2000;

    public async Task<T> WithLockedLedgerAsync<T>(
        string workspaceId, IUsagePeriodProvider periods,
        Func<WorkspaceLedger, UsagePeriod, DateTime, Task<T>> work, CancellationToken cancellationToken)
    {
        async Task<T> ApplyAsync(WorkspaceLedger ledger, CancellationToken ct)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var period = await periods.GetPeriodAsync(workspaceId, now, ct);
            if (period.Start < ledger.PeriodStart || period.End <= period.Start)
                throw new DbUpdateConcurrencyException("The billing period moved behind the ledger.");
            ledger.RollTo(period.Start);
            return await work(ledger, period, now);
        }

        if (!Database.IsNpgsql())
        {
            // SQLite (tests) has one writer at a time; the concurrency token still guards the row.
            var existing = await Ledgers.FirstOrDefaultAsync(l => l.WorkspaceId == workspaceId, cancellationToken);
            if (existing is null)
            {
                existing = WorkspaceLedger.Create(workspaceId, DateTime.UnixEpoch);
                Ledgers.Add(existing);
            }
            return await ApplyAsync(existing, cancellationToken);
        }

        using var queue = await LedgerQueue.EnterAsync(Database.GetDbConnection().Database, workspaceId, cancellationToken);
        var strategy = Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async ct =>
        {
            ClearChanges();
            await using var transaction = await Database.BeginTransactionAsync(ct);
            // Wait at most this long for another request on the same workspace; then the caller gets a 503
            // (AccountsExecutionStrategy doesn't retry lock timeouts, so a held lock answers within seconds).
            await Database.ExecuteSqlRawAsync($"SET LOCAL lock_timeout = '{LedgerLockTimeoutMilliseconds}ms'", ct);
            var inserted = await Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO "WorkspaceLedgers" ("WorkspaceId", "PeriodStart", "IncludedUsedMicros", "IncludedGrantedMicros", "IncludedPlanMicros", "IncludedGrantSet", "CreditMicros", "ReservedMicros", "OnDemandUsedMicros", "OnDemandBilledMicros", "Version")
                SELECT {workspaceId}, {DateTime.UnixEpoch}, 0, 0, 0, FALSE, 0, 0, 0, 0, 0
                FROM "Workspaces" WHERE "Id" = {workspaceId}
                ON CONFLICT ("WorkspaceId") DO NOTHING
                """, ct);
            var ledger = await Ledgers
                .FromSqlInterpolated($"""SELECT * FROM "WorkspaceLedgers" WHERE "WorkspaceId" = {workspaceId} FOR UPDATE""")
                .SingleOrDefaultAsync(ct) ?? throw Workspace.NotFound();
            // Billing writers have a separate lock. Detect a change between the period and entitlement
            // reads without taking that lock while a plan change waits on Stripe. Retry the entire
            // transaction, including the clock and period, if it changed under us.
            Task<uint?> BillingVersionAsync() => WorkspaceBillings.AsNoTracking()
                .Where(b => b.WorkspaceId == workspaceId).Select(b => (uint?)b.Version).SingleOrDefaultAsync(ct);
            var version = await BillingVersionAsync();
            var result = await ApplyAsync(ledger, ct);
            // A replay may have returned without saving. Never expose the temporary seed period.
            if (inserted != 0 && Entry(ledger).State == EntityState.Modified)
                await SaveChangesAsync(ct);
            if (version != await BillingVersionAsync())
                throw new DbUpdateConcurrencyException("Billing changed during a ledger operation.");
            await CommitAsync(transaction, ct);
            return result;
        }, cancellationToken);
    }

    /// <summary>
    /// How long a billing operation waits for another one on the same workspace. Longer than the ledger's: billing
    /// work calls Stripe while holding the lock.
    /// </summary>
    public const int BillingLockTimeoutMilliseconds = 30_000;

    public async Task<T> WithLockedBillingAsync<T>(
        string workspaceId, Func<WorkspaceBilling, Task<T>> work, CancellationToken cancellationToken)
    {
        if (!Database.IsNpgsql())
        {
            // SQLite (tests): one writer at a time; the concurrency token still guards the row.
            var existing = await WorkspaceBillings.FirstOrDefaultAsync(b => b.WorkspaceId == workspaceId, cancellationToken);
            if (existing is null)
            {
                existing = WorkspaceBilling.Create(workspaceId);
                WorkspaceBillings.Add(existing);
            }
            return await work(existing);
        }

        var strategy = Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async ct =>
        {
            ClearChanges();
            await using var transaction = await Database.BeginTransactionAsync(ct);
            await Database.ExecuteSqlRawAsync($"SET LOCAL lock_timeout = '{BillingLockTimeoutMilliseconds}ms'", ct);
            await Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO "WorkspaceBillings" ("WorkspaceId", "Status", "Items", "CancelAtPeriodEnd", "OnDemandEnabled", "SpendLimitMicros", "Version")
                VALUES ({workspaceId}, {nameof(SubscriptionStatus.None)}, '[]', FALSE, FALSE, 0, 0)
                ON CONFLICT ("WorkspaceId") DO NOTHING
                """, ct);
            var billing = await WorkspaceBillings
                .FromSqlInterpolated($"""SELECT * FROM "WorkspaceBillings" WHERE "WorkspaceId" = {workspaceId} FOR UPDATE""")
                .SingleAsync(ct);
            var result = await work(billing);
            await CommitAsync(transaction, ct);
            return result;
        }, cancellationToken);
    }
}
