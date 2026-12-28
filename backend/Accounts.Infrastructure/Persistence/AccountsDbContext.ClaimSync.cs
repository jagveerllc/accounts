using Accounts.Application.Entitlements;
using Accounts.Domain.Billing;
using Accounts.Domain.ClaimSync;
using Accounts.Domain.Entitlements;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Infrastructure.Persistence;

public sealed partial class AccountsDbContext
{
    private readonly HashSet<string> _workspacesToSync = new(StringComparer.Ordinal);

    public Task EnqueueWorkspaceClaimSyncAsync(string workspaceId, CancellationToken cancellationToken = default)
    {
        _workspacesToSync.Add(workspaceId);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Queues a claim sync for every account whose claim this save may change.
    /// </summary>
    /// <returns>Existing workspaces whose claim revision must go up: shared fields or entitlements changed.</returns>
    private async Task<IReadOnlyCollection<string>> EnqueueClaimSyncsAsync(CancellationToken cancellationToken)
    {
        ChangeTracker.DetectChanges();

        var revised = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in ChangeTracker.Entries<OperatorDecision>()
            .Where(e => (e.State == EntityState.Added || e.State == EntityState.Modified) &&
                        e.Entity.Action != "pending" && !e.Entity.Scope.StartsWith("admission:", StringComparison.Ordinal)))
        {
            revised.Add(entry.Entity.Target);
            _workspacesToSync.Add(entry.Entity.Target);
        }
        foreach (var entry in ChangeTracker.Entries<WorkspaceBilling>())
        {
            var refundBoundaryChanged = entry.Entity.RefundedPeriodStart != null &&
                (entry.Property(b => b.CurrentPeriodStart).IsModified || entry.Property(b => b.CurrentPeriodEnd).IsModified);
            if (entry.State == EntityState.Modified && (refundBoundaryChanged || EntitlementFields.Any(f => entry.Property(f).IsModified)) ||
                entry.State == EntityState.Added && entry.Entity.StripeSubscriptionId is not null)
            {
                revised.Add(entry.Entity.WorkspaceId);
                _workspacesToSync.Add(entry.Entity.WorkspaceId);
            }
        }

        var accounts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in ChangeTracker.Entries<WorkspaceMember>())
        {
            if (entry.State is EntityState.Added or EntityState.Deleted ||
                (entry.State == EntityState.Modified && entry.Property(m => m.Role).IsModified))
            {
                accounts.Add(entry.Entity.AccountId);
                // A workspace without limits gets its plan's back when who created it no longer owns it.
                if (entry.State != EntityState.Added && await this.IsUnlimitedAsync(entry.Entity.AccountId, cancellationToken))
                {
                    revised.Add(entry.Entity.WorkspaceId);
                    _workspacesToSync.Add(entry.Entity.WorkspaceId);
                }
            }
        }

        var workspaces = new HashSet<string>(_workspacesToSync, StringComparer.Ordinal);
        foreach (var entry in ChangeTracker.Entries<Workspace>())
        {
            if (entry.State == EntityState.Modified &&
                (entry.Property(w => w.Name).IsModified || entry.Property(w => w.Slug).IsModified ||
                 entry.Property(w => w.DeletedAt).IsModified))
            {
                workspaces.Add(entry.Entity.Id);
                revised.Add(entry.Entity.Id);
            }
        }

        if (workspaces.Count > 0)
        {
            var ids = workspaces.ToList();
            accounts.UnionWith(await Members.AsNoTracking()
                .Where(m => ids.Contains(m.WorkspaceId))
                .Select(m => m.AccountId)
                .ToListAsync(cancellationToken));
            accounts.UnionWith(ChangeTracker.Entries<WorkspaceMember>()
                .Where(e => e.State != EntityState.Deleted && workspaces.Contains(e.Entity.WorkspaceId))
                .Select(e => e.Entity.AccountId));
        }

        if (accounts.Count == 0)
            return revised;

        var queued = ChangeTracker.Entries<ClaimSyncRequest>()
            .Where(e => e.State == EntityState.Added)
            .Select(e => e.Entity.AccountId)
            .ToHashSet(StringComparer.Ordinal);
        var now = _time.GetUtcNow().UtcDateTime;
        foreach (var accountId in accounts.Where(a => !queued.Contains(a)))
            ClaimSyncRequests.Add(ClaimSyncRequest.For(accountId, now));
        return revised;
    }

    /// <summary>Billing fields that change a workspace's entitlements (and so its claim revision).</summary>
    private static readonly string[] EntitlementFields =
    [
        nameof(WorkspaceBilling.StripeSubscriptionId), nameof(WorkspaceBilling.Status), nameof(WorkspaceBilling.Items),
        nameof(WorkspaceBilling.RetainedItems), nameof(WorkspaceBilling.RetainedUntil), nameof(WorkspaceBilling.PastDueSince),
        nameof(WorkspaceBilling.RefundedPeriodStart), nameof(WorkspaceBilling.RefundedPeriodEnd),
        nameof(WorkspaceBilling.NextEntitlementChangeAt)
    ];

    /// <summary>
    /// Increments the claim revision (<c>v</c>) of each workspace with one atomic UPDATE: the row lock it takes orders
    /// concurrent changes, so the revision grows strictly in commit order.
    /// </summary>
    private async Task ReviseAsync(IReadOnlyCollection<string> workspaceIds, CancellationToken cancellationToken)
    {
        foreach (var id in workspaceIds.Order(StringComparer.Ordinal))
            await Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "Workspaces" SET "ClaimRevision" = "ClaimRevision" + 1 WHERE "Id" = {id}""", cancellationToken);
    }
}
