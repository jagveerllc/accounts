using Accounts.Application.Notifications;
using Accounts.Domain.Accounts;
using Accounts.Domain.Invitations;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Infrastructure.Persistence;

public sealed partial class AccountsDbContext
{
    /// <summary>The changes already turned into emails, so a save that is tried again doesn't queue them twice.</summary>
    private readonly HashSet<object> _notified = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The membership and security email outbox (<see cref="NotificationOutbox"/>): queues the emails this save's
    /// changes send, in its transaction. Activity entries say what happened to whom; an accepted invitation who invited;
    /// a deleted account's original values the address it had (the change clears it).
    /// </summary>
    private void EnqueueNotificationEmails()
    {
        ChangeTracker.DetectChanges();
        var now = _time.GetUtcNow().UtcDateTime;
        var emails = new List<NotificationEmail>();
        foreach (var entry in ChangeTracker.Entries<WorkspaceActivity>().Where(e => e.State == EntityState.Added).ToList())
        {
            if (_notified.Add(entry.Entity))
                emails.AddRange(NotificationOutbox.ForActivity(entry.Entity));
        }
        foreach (var entry in ChangeTracker.Entries<Invitation>()
                     .Where(e => e.State == EntityState.Modified && e.Property(i => i.AcceptedAt).IsModified &&
                                 e.Property(i => i.AcceptedAt).OriginalValue is null && e.Entity.AcceptedAt is not null)
                     .ToList())
        {
            if (_notified.Add(entry.Entity) && NotificationOutbox.ForAcceptedInvitation(entry.Entity, now) is { } email)
                emails.Add(email);
        }
        foreach (var entry in ChangeTracker.Entries<Account>()
                     .Where(e => e.State == EntityState.Modified && e.Property(a => a.DeletedAt).IsModified &&
                                 e.Property(a => a.DeletedAt).OriginalValue is null && e.Entity.DeletedAt is not null)
                     .ToList())
        {
            if (_notified.Add(entry.Entity) && NotificationOutbox.ForDeletedAccount(
                    entry.Entity.Id, entry.Property(a => a.Email).OriginalValue,
                    entry.Property(a => a.EmailVerified).OriginalValue, now) is { } email)
                emails.Add(email);
        }
        NotificationEmails.AddRange(emails);
    }
}
