using Accounts.Domain.Accounts;
using Accounts.Domain.Billing;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Infrastructure.Persistence;

public sealed partial class AccountsDbContext
{
    /// <summary>
    /// Queues a <see cref="BillingCustomerUpdate"/> for each workspace with a Stripe customer whose billing name or email
    /// this change may make stale: a Team renamed, an Owner who stops being one (role change, transfer, leaving,
    /// removal), an Owner's email, or a Personal workspace's person's name. The billing worker updates the customer
    /// only where Stripe still has the old value.
    /// </summary>
    private async Task EnqueueBillingCustomerUpdatesAsync(CancellationToken cancellationToken)
    {
        ChangeTracker.DetectChanges();
        var updates = new List<(string WorkspaceId, BillingCustomerField Field, string From, string? AccountId)>();
        foreach (var entry in ChangeTracker.Entries<Workspace>())
        {
            if (entry.State == EntityState.Modified && entry.Entity.Kind == WorkspaceKind.Team && entry.Entity.DeletedAt is null &&
                entry.Property(w => w.Name).IsModified && entry.Property(w => w.Name).OriginalValue is { Length: > 0 } before &&
                before != entry.Entity.Name)
                updates.Add((entry.Entity.Id, BillingCustomerField.Name, before, null));
        }

        var departed = ChangeTracker.Entries<WorkspaceMember>()
            .Where(e => e.Property(m => m.Role).OriginalValue == WorkspaceRole.Owner &&
                        (e.State == EntityState.Deleted ||
                         e.State == EntityState.Modified && e.Entity.Role != WorkspaceRole.Owner))
            .Select(e => (e.Entity.WorkspaceId, e.Entity.AccountId))
            .ToList();
        var changedAccounts = ChangeTracker.Entries<Account>()
            .Where(e => e.State == EntityState.Modified && !e.Entity.IsDeleted &&
                        (e.Property(a => a.Email).IsModified || e.Property(a => a.Name).IsModified))
            .ToList();
        if (updates.Count == 0 && departed.Count == 0 && changedAccounts.Count == 0)
            return;

        // The emails before this change: an account deleted in the same change has its email cleared already.
        var emails = ChangeTracker.Entries<Account>().ToDictionary(e => e.Entity.Id, e => e.Property(a => a.Email).OriginalValue);
        var unknown = departed.Select(d => d.AccountId).Where(id => !emails.ContainsKey(id)).Distinct().ToList();
        if (unknown.Count > 0)
        {
            foreach (var account in await Accounts.AsNoTracking().Where(a => unknown.Contains(a.Id))
                         .Select(a => new { a.Id, a.Email }).ToListAsync(cancellationToken))
                emails[account.Id] = account.Email;
        }
        foreach (var (workspaceId, accountId) in departed)
        {
            if (emails.GetValueOrDefault(accountId) is { Length: > 0 } email)
                updates.Add((workspaceId, BillingCustomerField.Email, email, accountId));
        }

        if (changedAccounts.Count > 0)
        {
            var ids = changedAccounts.Select(e => e.Entity.Id).ToList();
            var owned = await (from m in Members.AsNoTracking()
                               join w in Workspaces.AsNoTracking() on m.WorkspaceId equals w.Id
                               where ids.Contains(m.AccountId) && m.Role == WorkspaceRole.Owner && w.DeletedAt == null
                               select new { m.WorkspaceId, m.AccountId, w.Kind }).ToListAsync(cancellationToken);
            foreach (var entry in changedAccounts)
            {
                var email = entry.Property(a => a.Email);
                var name = entry.Property(a => a.Name);
                foreach (var workspace in owned.Where(o => o.AccountId == entry.Entity.Id))
                {
                    if (email.IsModified && email.OriginalValue is { Length: > 0 } oldEmail && oldEmail != entry.Entity.Email)
                        updates.Add((workspace.WorkspaceId, BillingCustomerField.Email, oldEmail, entry.Entity.Id));
                    if (workspace.Kind == WorkspaceKind.Personal && name.IsModified && name.OriginalValue is { Length: > 0 } oldName &&
                        oldName != entry.Entity.Name)
                        updates.Add((workspace.WorkspaceId, BillingCustomerField.Name, oldName, entry.Entity.Id));
                }
            }
        }
        if (updates.Count == 0)
            return;

        var workspaceIds = updates.Select(u => u.WorkspaceId).Distinct().ToList();
        var customers = (await WorkspaceBillings.AsNoTracking()
                .Where(b => workspaceIds.Contains(b.WorkspaceId) && b.StripeCustomerId != null)
                .Select(b => b.WorkspaceId)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        var now = _time.GetUtcNow().UtcDateTime;
        foreach (var update in updates.Where(u => customers.Contains(u.WorkspaceId)).Distinct())
            BillingCustomerUpdates.Add(BillingCustomerUpdate.For(update.WorkspaceId, update.Field, update.From, update.AccountId, now));
    }
}
