using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.BugReports;
using Accounts.Application.Catalog;
using Accounts.Application.ClaimSync;
using Accounts.Application.Common;
using Accounts.Application.Email;
using Accounts.Application.Invitations;
using Accounts.Domain.Accounts;
using Accounts.Domain.Invitations;
using Accounts.Domain.Moderation;
using Accounts.Domain.Workspaces;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using BugReport = Jagveer.Platform.Contracts.Accounts.BugReport;

namespace Accounts.Application.Notifications;

/// <summary>
/// Which membership and security emails a saved change sends (saas-design.md 12.17). The database context calls these
/// for every save, so each email is queued in the transaction of the change it reports, whichever handler made it:
/// <list type="bullet">
/// <item><c>member.role_changed</c> to Owner or Admin: the person whose role it is, unless they changed it themselves;</item>
/// <item><c>ownership.transferred</c>: the new Owner, and the previous one as a confirmation;</item>
/// <item><c>member.removed</c>: the person removed (leaving on one's own, <c>member.left</c>, sends nothing);</item>
/// <item>an accepted invitation: whoever sent it;</item>
/// <item>a deleted account: the verified address it had, which the account no longer keeps.</item>
/// </list>
/// </summary>
public static class NotificationOutbox
{
    public static IEnumerable<NotificationEmail> ForActivity(WorkspaceActivity entry)
    {
        switch (entry.Action)
        {
            case WorkspaceActivity.MemberRoleChanged
                when entry.TargetAccountId is { } target && target != entry.ActorAccountId && entry.To is "owner" or "admin":
                yield return NotificationEmail.RoleChanged(target, entry.WorkspaceId, entry.ActorAccountId, entry.From, entry.To!, entry.At);
                break;
            case WorkspaceActivity.OwnershipTransferred
                when entry.TargetAccountId is { } newOwner && entry.ActorAccountId is { } previousOwner && newOwner != previousOwner:
                yield return NotificationEmail.OwnershipReceived(newOwner, entry.WorkspaceId, previousOwner, entry.At);
                yield return NotificationEmail.OwnershipHandedOver(previousOwner, entry.WorkspaceId, newOwner, entry.At);
                break;
            case WorkspaceActivity.MemberRemoved
                when entry.TargetAccountId is { } removed && removed != entry.ActorAccountId:
                yield return NotificationEmail.RemovedFromTeam(removed, entry.WorkspaceId, entry.ActorAccountId, entry.From, entry.At);
                break;
        }
    }

    /// <summary>The email to the inviter of an invitation that was just accepted, or null.</summary>
    public static NotificationEmail? ForAcceptedInvitation(Invitation invitation, DateTime now) =>
        invitation.AcceptedByAccountId is { } joined && invitation.InvitedByAccountId.Length > 0 &&
        joined != invitation.InvitedByAccountId
            ? NotificationEmail.InvitationAccepted(invitation.InvitedByAccountId, invitation.WorkspaceId, joined,
                Workspace.RoleName(invitation.Role), invitation.AcceptedAt ?? now)
            : null;

    /// <summary>The email to a just-deleted account's former address (when it was verified), or null.</summary>
    public static NotificationEmail? ForDeletedAccount(string accountId, string? email, bool emailVerified, DateTime now) =>
        emailVerified && !string.IsNullOrWhiteSpace(email) ? NotificationEmail.AccountDeleted(accountId, email.Trim(), now) : null;
}

/// <summary>
/// Sends due emails from the outbox (<see cref="NotificationEmail"/>), then deletes rows sent or dropped more than
/// <see cref="NotificationEmail.Retention"/> ago, and invited addresses nobody invited for that long. Run by <see cref="NotificationEmailWorker"/>.
/// </summary>
/// <returns>How many emails were sent, dropped or rescheduled.</returns>
public sealed record SendNotificationEmailsCommand(int BatchSize = 50) : IRequest<int>;

public sealed class SendNotificationEmailsCommandHandler : IRequestHandler<SendNotificationEmailsCommand, int>
{
    private readonly PrivacyHashes _hashes;
    private readonly IAccountsDbContext _db;
    private readonly IEmailSender _email;
    private readonly ProductCatalog _catalog;
    private readonly AppOptions _app;
    private readonly BugReportOptions _bugReports;
    private readonly TimeProvider _time;
    private readonly ILogger<SendNotificationEmailsCommandHandler> _logger;

    public SendNotificationEmailsCommandHandler(
        PrivacyHashes hashes, IAccountsDbContext db, IEmailSender email, ProductCatalog catalog, IOptions<AppOptions> app,
        IOptions<BugReportOptions> bugReports, TimeProvider time, ILogger<SendNotificationEmailsCommandHandler> logger)
    {
        _hashes = hashes;
        _db = db;
        _email = email;
        _catalog = catalog;
        _app = app.Value;
        _bugReports = bugReports.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<int> Handle(SendNotificationEmailsCommand request, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var due = await _db.NotificationEmails
            .Where(e => e.SentAt == null && e.DroppedAt == null && e.NextAttemptAt <= now)
            .OrderBy(e => e.NextAttemptAt).ThenBy(e => e.Id)
            .Take(request.BatchSize)
            .ToListAsync(cancellationToken);

        foreach (var email in due)
        {
            await SendAsync(email, now, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
        }

        var cutoff = now - NotificationEmail.Retention;
        await _db.NotificationEmails
            .Where(e => e.SentAt < cutoff || e.DroppedAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
        var forgotten = now - InvitedAddress.Retention;
        await _db.InvitedAddresses
            .Where(a => a.BlockedAt == null && a.LastInvitedAt < forgotten)
            .ExecuteDeleteAsync(cancellationToken);
        return due.Count;
    }

    private async Task SendAsync(NotificationEmail email, DateTime now, CancellationToken cancellationToken)
    {
        if (now - email.CreatedAt > NotificationEmail.SendWindow)
        {
            email.Drop("stale", now);
            return;
        }

        var message = await ResolveAsync(email, cancellationToken);
        if (message.Drop is { } reason)
        {
            email.Drop(reason, now);
            return;
        }

        // A reversal can cancel a confirmation while an earlier email in this batch
        // is being delivered. Check the committed row immediately before sending.
        if (email.IdempotencyKey?.StartsWith("marketplace:refund:", StringComparison.Ordinal) == true &&
            !await _db.NotificationEmails.AsNoTracking().AnyAsync(e =>
                e.Id == email.Id && e.SentAt == null && e.DroppedAt == null, cancellationToken))
            return;

        try
        {
            if (message.App is { } app)
                await _email.SendAppEmailAsync(app, cancellationToken);
            else if (message.Bug is { } bug)
                await _email.SendBugReportAsync(bug, cancellationToken);
            else
                await _email.SendAccountNotificationAsync(message.Email!, cancellationToken);
            email.MarkSent(now);
            _logger.LogInformation("Sent the {Kind} email {Id}", email.Kind, email.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            email.Failed(ex.GetType().Name, now);
            _logger.LogWarning(ex, "Could not send the {Kind} email {Id} (attempt {Attempt})", email.Kind, email.Id, email.Attempts);
        }
    }

    private sealed record Resolved(AccountNotificationEmail? Email, string? Drop, AppEmail? App = null, BugReportEmail? Bug = null);

    /// <summary>
    /// The email as it is sent now, or why it is no longer sent: the recipient has no verified email any more, the Team
    /// is gone, or the change no longer holds (the role changed again, the person left or came back).
    /// </summary>
    private async Task<Resolved> ResolveAsync(NotificationEmail email, CancellationToken cancellationToken)
    {
        if (email.Kind == NotificationKind.AppInvitation)
            return await ResolveInvitationAsync(email, cancellationToken);
        if (email.Kind == NotificationKind.BugReport)
            return await ResolveBugReportAsync(email, cancellationToken);
        string to;
        if (email.Kind == NotificationKind.AccountDeleted)
        {
            if (email.Address is not { Length: > 0 } address)
                return new Resolved(null, "no-address");
            to = address;
        }
        else
        {
            var recipient = await _db.Accounts.AsNoTracking()
                .Where(a => a.Id == email.AccountId && a.DeletedAt == null && a.EmailVerified && a.Email != "")
                .Select(a => a.Email)
                .FirstOrDefaultAsync(cancellationToken);
            if (recipient is null)
                return new Resolved(null, "no-recipient");
            to = recipient;
        }
        if (email.Product is not null)
            return await ResolveAppEmailAsync(email, to, cancellationToken);

        Workspace? workspace = null;
        if (email.WorkspaceId is { } workspaceId)
        {
            workspace = await _db.Workspaces.AsNoTracking().Include(w => w.Members)
                .FirstOrDefaultAsync(w => w.Id == workspaceId, cancellationToken);
            if (workspace is null || workspace.IsDeleted && email.Kind != NotificationKind.RemovedFromTeam)
                return new Resolved(null, "workspace-deleted");
            var member = workspace.FindMember(email.AccountId);
            var stillTrue = email.Kind switch
            {
                NotificationKind.RoleChanged or NotificationKind.OwnershipReceived =>
                    member is not null && Workspace.RoleName(member.Role) == email.ToRole,
                NotificationKind.OwnershipHandedOver or NotificationKind.InvitationAccepted => member is not null,
                NotificationKind.RemovedFromTeam => member is null,
                _ => true
            };
            if (!stillTrue)
                return new Resolved(null, "changed-since");
        }

        var people = new[] { email.ActorAccountId, email.SubjectAccountId }.OfType<string>().Distinct().ToList();
        var names = await _db.Accounts.AsNoTracking()
            .Where(a => people.Contains(a.Id) && a.DeletedAt == null)
            .Select(a => new { a.Id, a.Name, a.Email })
            .ToDictionaryAsync(a => a.Id, a => (a.Name, a.Email), cancellationToken);
        string? NameOf(string? id) => id is not null && names.TryGetValue(id, out var person) ? person.Name : null;

        var url = email.Kind switch
        {
            NotificationKind.RemovedFromTeam or NotificationKind.AccountDeleted => null,
            _ when workspace is not null => _app.BuildUrl($"/w/{Uri.EscapeDataString(workspace.Id)}/members"),
            _ => null
        };
        var subjectEmail = email.Kind == NotificationKind.InvitationAccepted && email.SubjectAccountId is { } joined &&
                           names.TryGetValue(joined, out var who)
            ? who.Email
            : null;
        return new Resolved(new AccountNotificationEmail(
            to, email.Kind, workspace?.Name, NameOf(email.ActorAccountId), NameOf(email.SubjectAccountId), subjectEmail,
            email.FromRole, email.ToRole, url, email.CreatedAt), null);
    }

    /// <summary>An app's email as it is sent now, unless the person has turned that kind off since it was queued.</summary>
    private async Task<Resolved> ResolveAppEmailAsync(NotificationEmail email, string to, CancellationToken cancellationToken)
    {
        var preferences = await _db.NotificationPreferences.AsNoTracking()
            .FirstOrDefaultAsync(p => p.AccountId == email.AccountId, cancellationToken);
        var notice = email.Kind == NotificationKind.AppNotice;
        if (!notice && preferences?.Wants(email.Kind) != true)
            return new Resolved(null, "turned-off");
        var query = notice
            ? null
            : $"?token={preferences!.UnsubscribeToken}&kind={(email.Kind == NotificationKind.AppDigest ? "digest" : "activity")}";
        return new Resolved(null, null, new AppEmail(
            to, email.Kind, AppName(email), JsonSerializer.Deserialize<AppEmailContent>(email.Content!)!,
            _app.BuildUrl("/email"), query is null ? null : _app.BuildUrl("/unsubscribe" + query),
            query is null ? null : _app.BuildUrl("/api/email/unsubscribe" + query)));
    }

    /// <summary>The app's name, or null when it is Accounts itself.</summary>
    private string? AppName(NotificationEmail email) =>
        email.Product == ReportCase.EveryProduct ? null : _catalog.ProductName(email.Product!);

    /// <summary>A bug report as it is sent now, unless the installation has no address for them any more.</summary>
    private async Task<Resolved> ResolveBugReportAsync(NotificationEmail email, CancellationToken cancellationToken)
    {
        if (!_bugReports.Open)
            return new Resolved(null, "turned-off");
        var reporter = await _db.Accounts.AsNoTracking()
            .Where(a => a.Id == email.AccountId && a.DeletedAt == null)
            .Select(a => new { a.Name, Address = a.EmailVerified && a.Email != "" ? a.Email : null })
            .FirstOrDefaultAsync(cancellationToken);
        if (reporter is null)
            return new Resolved(null, "no-account");
        var report = JsonSerializer.Deserialize<BugReport>(email.Content!)!;
        var app = email.Product == ReportCase.EveryProduct ? _app.PublicUrl : _app.ProductLinks.GetValueOrDefault(email.Product!)?.AppUrl;
        return new Resolved(null, null, Bug: new BugReportEmail(
            _bugReports.Email!.Trim(), AppName(email), reporter.Name, reporter.Address,
            AppOptions.Link(app)?.TrimEnd('/') + report.Path, report, email.CreatedAt));
    }

    /// <summary>An invitation as it is sent now, unless the address has turned them off since it was queued.</summary>
    private async Task<Resolved> ResolveInvitationAsync(NotificationEmail email, CancellationToken cancellationToken)
    {
        var candidates = _hashes.Invitation(email.Address);
        var address = await _db.InvitedAddresses.AsNoTracking().FirstAsync(a => candidates.Contains(a.AddressHash), cancellationToken);
        if (address.IsBlocked)
            return new Resolved(null, "turned-off");
        var (page, oneClick) = _app.UnsubscribeUrls(address);
        return new Resolved(null, null, new AppEmail(
            email.Address!, email.Kind, _catalog.ProductName(email.Product!),
            JsonSerializer.Deserialize<AppEmailContent>(email.Content!)!, null, page, oneClick));
    }
}

/// <summary>Sends the outbox's emails (<see cref="SendNotificationEmailsCommand"/>) every 30 seconds.</summary>
public sealed class NotificationEmailWorker : LeasedWorker
{
    private const int BatchSize = 50;

    public NotificationEmailWorker(IServiceScopeFactory scopes, ILogger<NotificationEmailWorker> logger)
        : base(scopes, logger)
    {
    }

    protected override string LeaseName => "notification-emails";

    protected override TimeSpan Interval => TimeSpan.FromSeconds(30);

    protected override async Task<bool> RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        await services.GetRequiredService<IMediator>().Send(new SendNotificationEmailsCommand(BatchSize), cancellationToken) >= BatchSize;
}
