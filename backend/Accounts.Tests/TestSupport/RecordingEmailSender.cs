using Accounts.Application.Email;

namespace Accounts.Tests.TestSupport;

/// <summary>Keeps every email "sent", by kind; sends to an address in <see cref="Failing"/> throw, as a down server would.</summary>
public sealed class RecordingEmailSender : IEmailSender
{
    public List<InvitationEmail> Invitations { get; } = [];

    public List<UsageAlertEmail> Alerts { get; } = [];

    public List<AccountNotificationEmail> Notifications { get; } = [];

    public List<AppEmail> AppEmails { get; } = [];

    public List<BugReportEmail> BugReports { get; } = [];

    /// <summary>Addresses whose sends fail.</summary>
    public HashSet<string> Failing { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task SendInvitationAsync(InvitationEmail email, CancellationToken cancellationToken) =>
        Record(Invitations, email, email.To);

    public Task SendUsageAlertAsync(UsageAlertEmail email, CancellationToken cancellationToken) =>
        Record(Alerts, email, email.To);

    public Task SendAccountNotificationAsync(AccountNotificationEmail email, CancellationToken cancellationToken) =>
        Record(Notifications, email, email.To);

    public Func<Task>? BeforeAppSend { get; set; }

    public async Task SendAppEmailAsync(AppEmail email, CancellationToken cancellationToken)
    {
        if (BeforeAppSend != null) await BeforeAppSend();
        await Record(AppEmails, email, email.To);
    }

    public Task SendBugReportAsync(BugReportEmail email, CancellationToken cancellationToken) =>
        Record(BugReports, email, email.To);

    private Task Record<T>(List<T> list, T email, string to)
    {
        if (Failing.Contains(to))
            throw new InvalidOperationException("SMTP is down");
        lock (list)
            list.Add(email);
        return Task.CompletedTask;
    }
}
