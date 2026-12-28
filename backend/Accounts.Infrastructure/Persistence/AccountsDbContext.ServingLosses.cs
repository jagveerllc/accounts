using Accounts.Application.Billing;
using Accounts.Application.Entitlements;
using Accounts.Domain.Billing;
using Accounts.Domain.Entitlements;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Infrastructure.Persistence;

public sealed partial class AccountsDbContext
{
    /// <summary>
    /// Ayrport's serving-loss feed (<c>ServingLossFeed</c>): keeps the next serving deadline of each billing row and
    /// Ayrport instance (<see cref="AyrportServingSchedule.Deadline"/>) and records a loss in this transaction when serving ends:
    /// <list type="bullet">
    /// <item>a deadline passed and nothing covers serving any more (a cancellation at the period end, a renewal Stripe
    /// reports as failed or ended), at that deadline. While the renewal is only pending (an active subscription that
    /// isn't set to cancel, <see cref="AyrportServingSchedule.RenewalPending"/>), the deadline is kept and nothing is
    /// recorded; a renewal that arrives (even with its invoice still a draft) covers serving again, so it never was a
    /// loss;</item>
    /// <item>the right ends before its deadline (a failed renewal payment, a plan change, an immediate cancellation),
    /// now;</item>
    /// <item>a workspace is deleted, now.</item>
    /// </list>
    /// </summary>
    private async Task EnqueueServingLossesAsync(CancellationToken ct)
    {
        if (_catalog is null) return;
        foreach (var product in _catalog.Products.Values.Where(p => p.ProductId == AyrportServingSchedule.Product))
            await EnqueueServingLossesAsync(product.Key, ct);
    }

    private async Task EnqueueServingLossesAsync(string product, CancellationToken ct)
    {
        ChangeTracker.DetectChanges();
        var now = _time.GetUtcNow().UtcDateTime;
        var changed = ChangeTracker.Entries<WorkspaceBilling>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified).ToList();
        var ids = changed.Select(e => e.Entity.WorkspaceId).ToArray();
        var deadlines = ids.Length > 0
            ? await ServingDeadlines.Where(d => d.InstanceId == product && ids.Contains(d.WorkspaceId))
                .ToDictionaryAsync(d => d.WorkspaceId, ct)
            : [];
        var unlimited = await this.WithoutLimitsAsync(ids, ct);
        foreach (var entry in changed)
        {
            var row = deadlines.GetValueOrDefault(entry.Entity.WorkspaceId);
            var old = row?.Deadline;
            void SetDeadline(DateTime? value)
            {
                if (value == null)
                {
                    if (row != null) ServingDeadlines.Remove(row);
                }
                else if (row != null)
                    row.Deadline = value.Value;
                else
                    ServingDeadlines.Add(new ServingDeadline
                    {
                        InstanceId = product, WorkspaceId = entry.Entity.WorkspaceId, Deadline = value.Value
                    });
            }
            var next = AyrportServingSchedule.Deadline(entry.Entity, _catalog!, now, product);
            // It serves with or without a plan.
            if (unlimited.Contains(entry.Entity.WorkspaceId))
            {
                SetDeadline(next);
                continue;
            }
            // A paid offer can cover Ayrport without granting publication. Like the availability
            // API, prefer that profile to a complimentary grant unless the operator explicitly overrode it.
            // A first purchase can therefore end serving even when no paid deadline existed before.
            if (next == null && (old != null || (_billingEnabled &&
                    AyrportServingSchedule.CoveredThrough(entry.Entity, now) > now &&
                    PlanCalculator.Compute(entry.Entity, _catalog!, now, TimeSpan.Zero)?.ProductTiers
                        .ContainsKey(product) == true)))
            {
                var at = old is { } deadline && deadline < now ? deadline : now;
                var id = entry.Entity.WorkspaceId;
                var covering = await OperatorDecisions.AsNoTracking().Where(d =>
                    (d.Scope == product ||
                     d.Scope == OperatorAccess.Suspension + product && d.Action == "suspend") &&
                    d.Target == id && d.CreatedAt <= at &&
                    (d.ExpiresAt == null || d.ExpiresAt > at) && (d.ReplacedAt == null || d.ReplacedAt > at))
                    .OrderByDescending(d => d.Action == "suspend").ThenByDescending(d => d.Revision).FirstOrDefaultAsync(ct);
                if (covering != null)
                {
                    bool Serves(WorkspaceBilling? row) =>
                        ServingEntitlementService.Decide(_catalog!, _billingEnabled, product,
                            row, covering, at).CanServe;
                    // Suspension and an explicit override have their own durable transition and expiry.
                    if (covering.Action == "suspend" || covering.Override || Serves(entry.Entity))
                    {
                        SetDeadline(null);
                        continue;
                    }
                    if (old == null && covering.Action == "grant")
                    {
                        var before = entry.State == EntityState.Added
                            ? null : (WorkspaceBilling)entry.OriginalValues.ToObject();
                        if (Serves(before))
                            AddServingLoss(ServingLossEvent.Create(
                                $"{product}:displaced:{id}:{entry.Entity.Version}", product, id, now, now));
                    }
                }
            }
            // A passed deadline followed by a renewal that covers serving again (late, or with its invoice still a
            // draft: next is set) was no loss.
            if (old is { } previous && previous <= now && next is null)
            {
                if (AyrportServingSchedule.RenewalPending(entry.Entity, _catalog!, product))
                    next = previous;
                else
                    AddServingLoss(ServingLossEvent.Create(
                        $"{product}:deadline:{entry.Entity.WorkspaceId}:{previous.Ticks}", product,
                        entry.Entity.WorkspaceId, previous, now));
            }
            else if (old is { } future && future > now && next is null)
                AddServingLoss(ServingLossEvent.Create(
                    $"{product}:revoked:{entry.Entity.WorkspaceId}:{entry.Entity.Version}", product,
                    entry.Entity.WorkspaceId, now, now));
            SetDeadline(next);
        }
        // A workspace deleted here (a Team deleted, or an account's workspaces when accounts are deleted) can't serve
        // either; the feed tells the product at once, and availability then answers it as unknown.
        foreach (var entry in ChangeTracker.Entries<Workspace>()
            .Where(e => e.State == EntityState.Deleted ||
                        e.State == EntityState.Modified && e.Property(w => w.DeletedAt).IsModified &&
                        e.Entity.DeletedAt is not null))
            AddServingLoss(ServingLossEvent.Create(
                $"{product}:deleted:{entry.Entity.Id}", product, entry.Entity.Id, now, now));
    }

    private long _provisionalServingLossId;

    /// <summary>
    /// Tracks a new loss under a provisional negative ID, so several losses in one save (two workspaces deleted with
    /// an account) don't collide on the unassigned key; <see cref="AssignFeedIdsAsync"/> gives the real ones.
    /// </summary>
    public void AddServingLoss(ServingLossEvent loss)
    {
        loss.AssignId(--_provisionalServingLossId);
        ServingLossEvents.Add(loss);
    }

    /// <summary>Drops a loss that is recorded already: the same end can be found by a save and by the feed's reader.</summary>
    private Task AssignServingLossIdsAsync(CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return AssignFeedIdsAsync<ServingLossEvent>(cancellationToken, async loss =>
            !seen.Add(loss.SourceKey) ||
            await ServingLossEvents.AsNoTracking().AnyAsync(e => e.SourceKey == loss.SourceKey, cancellationToken));
    }
}
