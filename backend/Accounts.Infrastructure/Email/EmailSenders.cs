using System.Globalization;
using System.Text;
using Accounts.Application.Email;
using Accounts.Domain.Accounts;
using Accounts.Domain.Usage;
using MailKit;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Accounts.Infrastructure.Email;

public enum EmailProvider
{
    /// <summary>Writes each message, including links, to the log. For development.</summary>
    Log,

    /// <summary>Sends through an SMTP server.</summary>
    Smtp
}

/// <summary>The <c>Email</c> configuration section.</summary>
public sealed class EmailOptions
{
    public const string SectionName = "Email";

    public EmailProvider Provider { get; set; } = EmailProvider.Log;

    public string From { get; set; } = "no-reply@localhost";

    public string FromName { get; set; } = "Jagveer account";

    /// <summary>Optional plain-text installation branding for all central mail, including service notices.</summary>
    public string? SubjectPrefix { get; set; }
    public string? Footer { get; set; }

    public SmtpOptions Smtp { get; set; } = new();
}

/// <summary>How the SMTP connection is secured (<c>Email:Smtp:Security</c>).</summary>
public enum SmtpSecurity
{
    /// <summary>TLS from the start on port 465, STARTTLS on any other port.</summary>
    Auto,

    /// <summary>A plain connection upgraded with STARTTLS; fails when the server doesn't offer it.</summary>
    StartTls,

    /// <summary>TLS from the start (implicit TLS, "SMTPS"), usually port 465.</summary>
    Tls,

    /// <summary>No TLS at all: a local relay or a development server only.</summary>
    None
}

public sealed class SmtpOptions
{
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 587;

    public string? Username { get; set; }

    /// <summary>Secret.</summary>
    public string? Password { get; set; }

    /// <summary>How the connection is secured; unset is <see cref="SmtpSecurity.Auto"/>.</summary>
    public SmtpSecurity? Security { get; set; }

    /// <summary>The security in effect.</summary>
    public SmtpSecurity EffectiveSecurity => Security ?? SmtpSecurity.Auto;

    /// <summary>MailKit's connection option for <see cref="EffectiveSecurity"/> on <see cref="Port"/>.</summary>
    public SecureSocketOptions SocketOptions => EffectiveSecurity switch
    {
        SmtpSecurity.Auto => Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
        SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
        SmtpSecurity.Tls => SecureSocketOptions.SslOnConnect,
        _ => SecureSocketOptions.None
    };
}

public sealed class EmailOptionsValidator : IValidateOptions<EmailOptions>
{
    public ValidateOptionsResult Validate(string? name, EmailOptions options)
    {
        if (options.SubjectPrefix is { } prefix && (prefix.Length > 80 || prefix.Any(char.IsControl)) ||
            options.Footer is { } footer && (footer.Length > 500 || footer.Any(char.IsControl)) ||
            options.FromName is null || options.FromName.Any(char.IsControl))
            return ValidateOptionsResult.Fail("Email branding must use short, single-line text.");
        if (options.Provider != EmailProvider.Smtp)
            return ValidateOptionsResult.Success;

        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(options.Smtp.Host))
            failures.Add("Email:Smtp:Host is required when Email:Provider is 'smtp'.");
        if (!System.Net.Mail.MailAddress.TryCreate(options.From, out _))
            failures.Add("Email:From must be an email address when Email:Provider is 'smtp'.");
        if (options.Smtp.Port is <= 0 or > 65535)
            failures.Add("Email:Smtp:Port must be between 1 and 65535.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

internal static class InvitationMessage
{
    public const string TurnOff = "Turn off invitations to this address";

    public static string Subject(InvitationEmail email) => $"Join {email.WorkspaceName}";

    public static string Body(InvitationEmail email) =>
        $"""
        {email.InvitedByName} ({email.InvitedByEmail}) invited you to join the team "{email.WorkspaceName}" as {Article(email.Role.ToString())} {email.Role}.

        Accept the invitation:
        {email.AcceptUrl}

        Sign in with this email address ({email.To}) to accept. The link expires on {email.ExpiresAt:yyyy-MM-dd HH:mm} UTC.
        If you weren't expecting this, you can ignore this email.

        {TurnOff}: {email.UnsubscribeUrl}
        """;

    private static string Article(string word) => "AEIOU".Contains(char.ToUpperInvariant(word[0])) ? "an" : "a";
}

/// <summary>The usage alert email (<see cref="UsageAlertEmail"/>): plain text, amounts as dollars.</summary>
public static class UsageAlertMessage
{
    public static string Subject(UsageAlertEmail email)
    {
        var name = email.WorkspaceName ?? "Your Personal workspace";
        return (email.Kind, email.Threshold >= 100) switch
        {
            (UsageAlertKind.IncludedUsage, true) => $"{name} has used all of its included usage",
            (UsageAlertKind.IncludedUsage, false) => $"{name} has used {email.Threshold}% of its included usage",
            (_, true) => $"{name} has reached its on-demand spend limit",
            _ => $"{name} is at {email.Threshold}% of its on-demand spend limit"
        };
    }

    public static string Body(UsageAlertEmail email)
    {
        var name = email.WorkspaceName is { } team ? $"The team \"{team}\"" : "Your Personal workspace";
        var used = Dollars(email.UsedUsd);
        var limit = Dollars(email.LimitUsd);
        var ends = email.PeriodEnd.ToString("MMMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture);
        var what = email.Kind == UsageAlertKind.IncludedUsage
            ? $"{name} has used {used} of the {limit} of usage included in its plan for the period that ends on {ends}."
            : $"{name} has {used} of on-demand usage billed this period, of its {limit} spend limit. The period ends on {ends}.";
        var next = (email.Kind, email.Threshold >= 100) switch
        {
            (UsageAlertKind.IncludedUsage, true) =>
                "Further usage is paid from prepaid credit, then as on-demand usage if it's turned on. Without either, " +
                "metered features in the products stop until the next period.",
            (UsageAlertKind.IncludedUsage, false) =>
                "When it's used up, usage is paid from prepaid credit, then as on-demand usage if it's turned on.",
            (_, true) =>
                "Metered features in the products stop once credit is used up too, until the next period or until an " +
                "Owner or Admin raises the spend limit.",
            _ => "At the limit, metered features stop once credit is used up, until the next period or until an Owner or Admin raises it."
        };
        var preferences = email.PreferencesUrl is { } url
            ? $"\nChoose which usage alerts you get on your account page:\n{url}\n"
            : "";
        return $"""
            {what}

            {next}

            See the details:
            {email.Url}

            You get this email as an Owner or Admin of the workspace.{preferences}
            """;
    }

    /// <summary>"10.000000" as "$10.00"; amounts under a cent keep four places.</summary>
    public static string Dollars(string usd)
    {
        var amount = decimal.Parse(usd, System.Globalization.CultureInfo.InvariantCulture);
        var format = amount != 0 && Math.Abs(amount) < 0.01m ? "0.0000" : "#,0.00";
        return "$" + amount.ToString(format, System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// The membership and security emails (<see cref="AccountNotificationEmail"/>): plain text, one per change. Names are
/// one line of text (workspace and agent names refuse control characters; people's names come from the identity
/// provider and are only ever written into the text, which is never HTML).
/// </summary>
public static class AccountNotificationMessage
{
    public static string Subject(AccountNotificationEmail email)
    {
        var team = email.WorkspaceName ?? "a team";
        return email.Kind switch
        {
            NotificationKind.RoleChanged => $"You're now {Role(email.ToRole, article: true)} of {team}",
            NotificationKind.OwnershipReceived => $"You're now an Owner of {team}",
            NotificationKind.OwnershipHandedOver => $"You transferred ownership of {team}",
            NotificationKind.RemovedFromTeam => $"You were removed from {team}",
            NotificationKind.InvitationAccepted => $"{email.SubjectName ?? "Someone"} joined {team}",
            NotificationKind.AccountDeleted => "Your account was deleted",
            _ => "Your account"
        };
    }

    public static string Body(AccountNotificationEmail email)
    {
        var team = $"the team \"{email.WorkspaceName}\"";
        var actor = email.ActorName ?? "An Owner or Admin";
        var at = email.At.ToString("MMMM d, yyyy 'at' HH:mm 'UTC'", CultureInfo.InvariantCulture);
        var (what, more) = email.Kind switch
        {
            NotificationKind.RoleChanged => (
                email.FromRole is { } from
                    ? $"{actor} changed your role in {team} from {Role(from)} to {Role(email.ToRole)} on {at}."
                    : $"{actor} made you {Role(email.ToRole, article: true)} of {team} on {at}.",
                email.ToRole == "owner"
                    ? "As an Owner you can do everything in the team: manage its billing, members and settings, transfer " +
                      "ownership and delete the team."
                    : "As an Admin you manage the team's members, invitations and roles below Owner, and its settings."),
            NotificationKind.OwnershipReceived => (
                $"{actor} transferred ownership of {team} to you on {at}. You're now an Owner of the team; the previous Owner is an Admin.",
                "As an Owner you can do everything in the team: manage its billing, members and settings, transfer " +
                "ownership and delete the team."),
            NotificationKind.OwnershipHandedOver => (
                $"You transferred ownership of {team} to {email.SubjectName ?? "another member"} on {at}. You're now an Admin of the team.",
                "Only an Owner can make you an Owner again."),
            NotificationKind.RemovedFromTeam => (
                $"{actor} removed you from {team} on {at}.",
                "You no longer have access to the team in any product. Your Personal workspace and your other teams aren't affected."),
            NotificationKind.InvitationAccepted => (
                $"{Person(email.SubjectName, email.SubjectEmail)} accepted your invitation and joined {team} as {Role(email.ToRole, article: true)} on {at}.",
                ""),
            NotificationKind.AccountDeleted => (
                $"Your account ({email.To}) was deleted on {at}, with your Personal workspace and the teams where you " +
                "were the only person. You left your other teams.",
                "Every product erases what it kept about you. This can't be undone; you can create a new account with the " +
                "same email address at any time."),
            _ => ("Something changed in your account.", "")
        };

        var lines = new List<string> { what };
        if (more.Length > 0)
            lines.AddRange(["", more]);
        if (email.Url is { } url)
            lines.AddRange(["", "See it in your account:", url]);
        lines.AddRange(["", email.Kind switch
        {
            NotificationKind.AccountDeleted =>
                "If you didn't delete your account, someone else could sign in as you: tell the support team of the product you use.",
            NotificationKind.OwnershipHandedOver or NotificationKind.InvitationAccepted =>
                "You get this email to confirm a change made with your account.",
            _ => "If you don't recognise this change, tell an Owner of the team."
        }]);
        return string.Join("\n", lines) + "\n";
    }

    /// <summary>"owner" as "Owner", or "an Owner" with <paramref name="article"/>.</summary>
    private static string Role(string? role, bool article = false)
    {
        var name = string.IsNullOrEmpty(role) ? "member" : char.ToUpperInvariant(role[0]) + role[1..];
        return article ? ("AEIOU".Contains(name[0]) ? "an " : "a ") + name : name;
    }

    private static string Person(string? name, string? email) =>
        (name, email) switch
        {
            ({ Length: > 0 } n, { Length: > 0 } e) when !string.Equals(n, e, StringComparison.OrdinalIgnoreCase) => $"{n} ({e})",
            ({ Length: > 0 } n, _) => n,
            (_, { Length: > 0 } e) => e,
            _ => "Someone"
        };
}

/// <summary>
/// The bug report email (<see cref="BugReportEmail"/>): plain text, because all of it but the headings comes from
/// somebody's browser.
/// </summary>
public static class BugReportMessage
{
    private const int SubjectLength = 100;

    public static string Subject(BugReportEmail email, EmailOptions options)
    {
        var line = email.Report.Text.Trim().Split('\n')[0].Trim();
        if (line.Length > SubjectLength)
            line = line[..(char.IsHighSurrogate(line[SubjectLength - 1]) ? SubjectLength - 1 : SubjectLength)] + "…";
        return $"Bug in {email.ProductName ?? options.FromName}: {string.Concat(line.Select(c => char.IsControl(c) ? ' ' : c))}";
    }

    public static string Body(BugReportEmail email, EmailOptions options)
    {
        var report = email.Report;
        return $"""
            {report.Text.Trim()}

            From: {email.ReporterName} ({email.ReporterEmail ?? "no verified address"})
            App: {email.ProductName ?? options.FromName} {report.Version}
            Page: {email.PageUrl}
            Time: {email.At.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)}
            Browser: {report.Browser}
            Window: {report.Window}
            Language: {report.Language}

            Screenshot: {Attached(report.Screenshot)}
            Browser logs: {Attached(report.Log)}

            {(email.ReporterEmail is null ? "There is no address to answer to." : "Your answer to this email goes to the person who wrote it.")}
            """;
    }

    private static string Attached(object? part) => part is null ? "not included" : "attached";
}

/// <summary><c>Email:Provider=log</c>: logs the message instead of sending it.</summary>
public sealed class LogEmailSender : IEmailSender
{
    private readonly ILogger<LogEmailSender> _logger;

    public LogEmailSender(ILogger<LogEmailSender> logger) => _logger = logger;

    public Task SendInvitationAsync(InvitationEmail email, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Email (not sent, Email:Provider is log) to {To}: {Subject}. Accept link: {AcceptUrl}",
            email.To, InvitationMessage.Subject(email), email.AcceptUrl);
        return Task.CompletedTask;
    }

    public Task SendUsageAlertAsync(UsageAlertEmail email, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Email (not sent, Email:Provider is log) to {To}: {Subject}. Link: {Url}",
            email.To, UsageAlertMessage.Subject(email), email.Url);
        return Task.CompletedTask;
    }

    public Task SendAccountNotificationAsync(AccountNotificationEmail email, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Email (not sent, Email:Provider is log) to {To}: {Subject}",
            email.To, AccountNotificationMessage.Subject(email));
        return Task.CompletedTask;
    }

    public Task SendAppEmailAsync(AppEmail email, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Email (not sent, Email:Provider is log) from {Product} to {To}: {Subject}. Link: {Url}",
            email.ProductName ?? "Accounts", email.To, email.Content.Subject, email.Content.Action?.Url);
        return Task.CompletedTask;
    }

    /// <summary>Without what the person wrote, which isn't for the log.</summary>
    public Task SendBugReportAsync(BugReportEmail email, CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "Email (not sent, Email:Provider is log) to {To}: a bug report about {Product} {Version}",
            email.To, email.ProductName ?? "Accounts", email.Report.Version);
        return Task.CompletedTask;
    }
}

/// <summary>
/// <c>Email:Provider=smtp</c>, with MailKit: STARTTLS or implicit TLS (<see cref="SmtpOptions.SocketOptions"/>),
/// SMTPUTF8 when the server offers it, and one connection per message (the control plane sends few).
/// </summary>
public sealed class SmtpEmailSender : IEmailSender
{
    private readonly EmailOptions _options;

    public SmtpEmailSender(IOptions<EmailOptions> options) => _options = options.Value;

    public Task SendInvitationAsync(InvitationEmail email, CancellationToken cancellationToken) =>
        SendAsync(Message(_options, email), cancellationToken);

    public Task SendUsageAlertAsync(UsageAlertEmail email, CancellationToken cancellationToken) =>
        SendAsync(Message(_options, email.To, UsageAlertMessage.Subject(email), UsageAlertMessage.Body(email)), cancellationToken);

    public Task SendAccountNotificationAsync(AccountNotificationEmail email, CancellationToken cancellationToken) =>
        SendAsync(Message(_options, email.To, AccountNotificationMessage.Subject(email), AccountNotificationMessage.Body(email)), cancellationToken);

    public Task SendAppEmailAsync(AppEmail email, CancellationToken cancellationToken) =>
        SendAsync(Message(_options, email), cancellationToken);

    public Task SendBugReportAsync(BugReportEmail email, CancellationToken cancellationToken) =>
        SendAsync(Message(_options, email), cancellationToken);

    /// <summary>
    /// An app's email as it is sent: text and HTML, the app's name as the sender (<c>Email:FromName</c> when it is about
    /// every app), and for mail programs a one-click unsubscribe (RFC 8058).
    /// </summary>
    public static MimeMessage Message(EmailOptions options, AppEmail email)
    {
        var sender = email.ProductName ?? options.FromName;
        var message = Message(options, email.To, email.Content.Subject, AppEmailMessage.Text(email), sender);
        message.Body = new BodyBuilder
        {
            TextBody = message.TextBody, HtmlBody = AppEmailMessage.Html(email, sender, options.Footer)
        }.ToMessageBody();
        if (email.OneClickUnsubscribeUrl is { } url)
            AddUnsubscribe(message, url);
        return message;
    }

    /// <summary>A bug report as it is sent: from the app, answered to the person, with what they included as attachments.</summary>
    public static MimeMessage Message(EmailOptions options, BugReportEmail email)
    {
        var message = Message(options, email.To, BugReportMessage.Subject(email, options), BugReportMessage.Body(email, options),
            email.ProductName);
        if (email.ReporterEmail is { } reporter)
            message.ReplyTo.Add(new MailboxAddress(email.ReporterName, reporter));
        var body = new BodyBuilder { TextBody = message.TextBody };
        if (email.Report.Screenshot is { } screenshot)
            body.Attachments.Add("screenshot.jpg", screenshot, new ContentType("image", "jpeg"));
        if (email.Report.Log is { } log)
            body.Attachments.Add("browser-log.txt", Encoding.UTF8.GetBytes(log), new ContentType("text", "plain") { Charset = "utf-8" });
        message.Body = body.ToMessageBody();
        return message;
    }

    /// <summary>An invitation to a Team as it is sent.</summary>
    public static MimeMessage Message(EmailOptions options, InvitationEmail email)
    {
        var message = Message(options, email.To, InvitationMessage.Subject(email), InvitationMessage.Body(email));
        AddUnsubscribe(message, email.OneClickUnsubscribeUrl);
        return message;
    }

    private static void AddUnsubscribe(MimeMessage message, string url)
    {
        message.Headers.Add(HeaderId.ListUnsubscribe, $"<{url}>");
        message.Headers.Add(HeaderId.ListUnsubscribePost, "List-Unsubscribe=One-Click");
    }

    /// <summary>The message as it is sent: plain text, one recipient, and the configured sender, under the name of an app if given.</summary>
    public static MimeMessage Message(EmailOptions options, string to, string subject, string body, string? sender = null)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(sender ?? options.FromName, options.From));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = string.IsNullOrWhiteSpace(options.SubjectPrefix) ? subject : $"{options.SubjectPrefix} {subject}";
        var text = string.IsNullOrWhiteSpace(options.Footer) ? body : $"{body}\n\n{options.Footer}";
        message.Body = new TextPart(MimeKit.Text.TextFormat.Plain) { Text = text };
        return message;
    }

    private async Task SendAsync(MimeMessage message, CancellationToken cancellationToken)
    {
        using var _ = message;
        var smtp = _options.Smtp;
        using var client = new MailKit.Net.Smtp.SmtpClient
        {
            Timeout = 15_000,
            // As System.Net.Mail did: a revocation server the cluster can't reach must not stop every email.
            CheckCertificateRevocation = false
        };
        await client.ConnectAsync(smtp.Host, smtp.Port, smtp.SocketOptions, cancellationToken);
        if (!string.IsNullOrEmpty(smtp.Username))
            await client.AuthenticateAsync(smtp.Username, smtp.Password ?? string.Empty, cancellationToken);
        await client.SendAsync(message, cancellationToken);
        await client.DisconnectAsync(quit: true, cancellationToken);
    }
}
