using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Domain.Billing;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Entitlements;

/// <summary>
/// The serving-loss feed (<c>GET /v1/entitlements/events</c>): materializes paid-through deadlines that have passed,
/// then reads the durable loss events in commit order. Events are recorded by <c>AccountsDbContext</c> in the same
/// transaction as the change that caused them (a lost plan, a deleted workspace).
/// </summary>
public sealed class ServingLossFeed(IAccountsDbContext db, ProductCatalog catalog, TimeProvider clock,
    OperatorAccess? access = null)
{
    /// <summary>The largest page (<c>limit</c>) the feed answers, and its default.</summary>
    public const int MaxPageSize = 100;

    /// <summary>Every event's <c>kind</c>: the workspace stopped being able to serve the product's content.</summary>
    public const string ServingLost = "serving_lost";

    /// <summary>Billing rows past their deadline read per page, pending renewals included.</summary>
    private const int MaxCandidates = 1000;

    public async Task<ServingLossPage> ReadAsync(string product, long after, int limit, CancellationToken ct)
    {
        if (catalog.IsAyrport(product))
        {
            if (access != null) await access.ExpireAsync(ct);
            await MaterializeDueAsync(product, MaxPageSize, ct);
        }
        var events = await db.ServingLossEvents.AsNoTracking()
            .Where(e => e.Product == product && e.Id > after)
            .OrderBy(e => e.Id).Take(limit)
            .Select(e => new ServingLossDto(e.Id, e.WorkspaceId, e.Product,
                ServingLost, new DateTimeOffset(DateTime.SpecifyKind(e.EffectiveAt, DateTimeKind.Utc))))
            .ToListAsync(ct);
        return new ServingLossPage(events, events.Count == 0 ? after : events[^1].Id);
    }

    /// <summary>
    /// Records the losses whose deadline has passed, even before a webhook or the billing worker touches the row. A
    /// deadline of an active subscription that isn't set to cancel waits when its renewal is pending
    /// (<see cref="AyrportServingSchedule.RenewalPending"/>), and Stripe's next word on it decides. One whose plan no
    /// longer publishes, only its retained items did (a decrease that dropped publishing, applied before the period
    /// end), has nothing to wait for: its loss is recorded at the deadline too.
    /// </summary>
    private async Task MaterializeDueAsync(string product, int batchSize, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        // Active, not cancelling and without retained items: a pending renewal, never a loss here. Rows with retained
        // items whose plan still publishes are pending renewals too (the catalog decides, so it's checked here): only
        // the rest take a billing row lock, so a renewal Stripe is late with isn't locked on every read.
        var query =
            from d in db.ServingDeadlines.AsNoTracking()
            join b in db.WorkspaceBillings.AsNoTracking() on d.WorkspaceId equals b.WorkspaceId
            where d.InstanceId == product && d.Deadline <= now &&
                  (!(b.Status == SubscriptionStatus.Active && !b.CancelAtPeriodEnd) || b.RetainedUntil != null)
            orderby d.Deadline, d.WorkspaceId
            select b;
        var candidates = await query.Take(MaxCandidates).ToListAsync(ct);
        var due = candidates.Where(b => !AyrportServingSchedule.RenewalPending(b, catalog, product))
            .Select(b => b.WorkspaceId).Take(batchSize).ToList();
        foreach (var workspaceId in due)
        {
            await db.WithLockedBillingAsync(workspaceId, async billing =>
            {
                var deadline = await db.ServingDeadlines.AsNoTracking()
                    .Where(d => d.InstanceId == product && d.WorkspaceId == workspaceId)
                    .Select(d => (DateTime?)d.Deadline).SingleOrDefaultAsync(ct);
                if (deadline <= now && !AyrportServingSchedule.RenewalPending(billing, catalog, product))
                {
                    billing.RecheckServingDeadlines();
                    await db.SaveChangesAsync(ct);
                }
                return true;
            }, ct);
            db.ClearChanges();
        }
    }
}

public sealed record ServingLossDto(long Id, string WorkspaceId, string Product, string Kind,
    DateTimeOffset EffectiveAt);

public sealed record ServingLossPage(IReadOnlyList<ServingLossDto> Events, long NextCursor);
