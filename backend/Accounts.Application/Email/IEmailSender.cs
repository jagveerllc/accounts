using Accounts.Domain.Accounts;
using Accounts.Domain.Usage;
using Accounts.Domain.Workspaces;
using BugReport = Jagveer.Platform.Contracts.Accounts.BugReport;

namespace Accounts.Application.Email;

/// <summary>An invitation to a Team.</summary>
/// <param name="InvitedByEmail">The sender's verified address: the name is whatever they typed when they signed up.</param>
/// <param name="UnsubscribeUrl">Stops every invitation to this address, without signing in.</param>
/// <param name="OneClickUnsubscribeUrl">The same for mail programs, which POST to it (RFC 8058).</param>
public sealed record InvitationEmail(
    string To,
    string WorkspaceName,
    string InvitedByName,
    string InvitedByEmail,
    WorkspaceRole Role,
    string AcceptUrl,
    DateTime ExpiresAt,
    string UnsubscribeUrl,
    string OneClickUnsubscribeUrl);

/// <summary>A usage alert (<c>UsageAlert</c>) for one of the workspace's Owners or Admins.</summary>
/// <param name="WorkspaceName">The Team's name, or null for a Personal workspace.</param>
/// <param name="UsedUsd">Included usage used, or on-demand usage billed, when the threshold was passed (USD decimal string).</param>
/// <param name="LimitUsd">The included usage, or the spend limit (USD decimal string).</param>
/// <param name="Url">The account center's Usage page (included usage) or Billing page (spend limit) for the workspace.</param>
/// <param name="PreferencesUrl">The account center's Email page, where people choose which alerts they get.</param>
public sealed record UsageAlertEmail(
    string To,
    string? WorkspaceName,
    UsageAlertKind Kind,
    int Threshold,
    string UsedUsd,
    string LimitUsd,
    DateTime PeriodEnd,
    string Url,
    string? PreferencesUrl = null);

/// <summary>A membership or security email (<see cref="NotificationEmail"/>), resolved for sending.</summary>
/// <param name="WorkspaceName">The Team it is about, or null (<see cref="NotificationKind.AccountDeleted"/>).</param>
/// <param name="ActorName">Who made the change, as named now; null when nobody can be named.</param>
/// <param name="SubjectName">The other person the email names (who joined, the new Owner), or null.</param>
/// <param name="SubjectEmail">That person's email, for an accepted invitation (the inviter typed it), or null.</param>
/// <param name="FromRole">The role before, in lower case, or null.</param>
/// <param name="ToRole">The role after, in lower case, or null.</param>
/// <param name="Url">A page of the account center to go on from, or null.</param>
/// <param name="At">When the change was made.</param>
public sealed record AccountNotificationEmail(
    string To,
    NotificationKind Kind,
    string? WorkspaceName,
    string? ActorName,
    string? SubjectName,
    string? SubjectEmail,
    string? FromRole,
    string? ToRole,
    string? Url,
    DateTime At);

/// <summary>An app's email (<see cref="QueueAppEmailCommand"/>), resolved for sending.</summary>
/// <param name="ProductName">The app's name: the sender people see. Null for Accounts itself.</param>
/// <param name="PreferencesUrl">The account center's Email page; null for an invitation, whose address may have no account.</param>
/// <param name="UnsubscribeUrl">Turns this kind of email off without signing in; null for a notice.</param>
/// <param name="OneClickUnsubscribeUrl">The same for mail programs, which POST to it (RFC 8058).</param>
public sealed record AppEmail(
    string To,
    NotificationKind Kind,
    string? ProductName,
    AppEmailContent Content,
    string? PreferencesUrl,
    string? UnsubscribeUrl,
    string? OneClickUnsubscribeUrl);

/// <summary>What someone wrote in "Report a bug", for whoever runs the installation.</summary>
/// <param name="ProductName">The app's name: the sender people see. Null for the account center.</param>
/// <param name="ReporterEmail">Their verified address, which an answer goes to. Null when they have none.</param>
/// <param name="PageUrl">Where they were, or only the path when the app has no address here.</param>
public sealed record BugReportEmail(
    string To, string? ProductName, string ReporterName, string? ReporterEmail, string PageUrl, BugReport Report, DateTime At);

/// <summary>
/// Sends the control plane's email. <c>Email:Provider</c> picks the implementation: <c>log</c> (default; writes
/// the message, including the link, to the log) or <c>smtp</c>.
/// </summary>
public interface IEmailSender
{
    Task SendInvitationAsync(InvitationEmail email, CancellationToken cancellationToken);

    Task SendUsageAlertAsync(UsageAlertEmail email, CancellationToken cancellationToken);

    Task SendAccountNotificationAsync(AccountNotificationEmail email, CancellationToken cancellationToken);

    Task SendAppEmailAsync(AppEmail email, CancellationToken cancellationToken);

    Task SendBugReportAsync(BugReportEmail email, CancellationToken cancellationToken);
}
