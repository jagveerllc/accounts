using Accounts.Domain.Common;
using Accounts.Domain.Usage;

namespace Accounts.Domain.Accounts;

/// <summary>How often a person wants a summary of what's new in each app.</summary>
public enum DigestFrequency
{
    Off,
    Weekly,
    Daily
}

/// <summary>
/// What a person wants to be emailed about (saas-design.md 12.17), once for every app: messages about them, summaries,
/// and the usage alerts they get as an Owner or Admin, for included usage and for the on-demand spend limit, each a
/// subset of <see cref="UsageAlert.Thresholds"/> (empty for none). One row per account, created on the first change or
/// the first email from an app; without one the defaults apply. Membership and security emails can't be turned off.
/// </summary>
public sealed class NotificationPreferences
{
    private NotificationPreferences()
    {
    }

    public const int UnsubscribeTokenMaxLength = 64;

    public string AccountId { get; private set; } = string.Empty;

    /// <summary>Messages from any app about something that concerns the person, such as a reply or a finished run.</summary>
    public bool Activity { get; private set; } = true;

    /// <summary>Summaries of what's new, one email per app that has something to tell.</summary>
    public DigestFrequency Digest { get; private set; } = DigestFrequency.Off;

    /// <summary>
    /// The secret in the person's unsubscribe links, which work without signing in. It can only turn emails off. It is stored
    /// as it is, not as a hash, because every later email carries the same link and old ones have to keep working.
    /// </summary>
    public string UnsubscribeToken { get; private set; } = string.Empty;

    /// <summary>The thresholds, in percent of the period's included usage, the person is emailed at.</summary>
    public IReadOnlyList<int> IncludedUsageAlerts { get; private set; } = UsageAlert.DefaultThresholds;

    /// <summary>The thresholds, in percent of the on-demand spend limit, the person is emailed at.</summary>
    public IReadOnlyList<int> SpendLimitAlerts { get; private set; } = UsageAlert.DefaultThresholds;

    public DateTime UpdatedAt { get; private set; }

    /// <summary>The preferences of someone who never changed them.</summary>
    /// <param name="unsubscribeToken">Required for a row that is stored.</param>
    public static NotificationPreferences Defaults(string accountId, string unsubscribeToken = "") =>
        new() { AccountId = accountId, UnsubscribeToken = unsubscribeToken };

    /// <summary>True when the person wants this kind of email from the apps. A notice always arrives.</summary>
    public bool Wants(NotificationKind kind) => kind switch
    {
        NotificationKind.AppActivity => Activity,
        NotificationKind.AppDigest => Digest != DigestFrequency.Off,
        _ => true
    };

    public void SetAppEmails(bool activity, DigestFrequency digest, DateTime now)
    {
        Activity = activity;
        Digest = digest;
        UpdatedAt = now;
    }

    /// <summary>Turns one kind of app email off, for an unsubscribe link.</summary>
    public void TurnOff(NotificationKind kind, DateTime now) =>
        SetAppEmails(kind != NotificationKind.AppActivity && Activity,
            kind == NotificationKind.AppDigest ? DigestFrequency.Off : Digest, now);

    public IReadOnlyList<int> UsageAlertsFor(UsageAlertKind kind) =>
        kind == UsageAlertKind.SpendLimit ? SpendLimitAlerts : IncludedUsageAlerts;

    /// <summary>Replaces the usage alert thresholds. Each must be one of <see cref="UsageAlert.Thresholds"/>.</summary>
    public void SetUsageAlerts(IEnumerable<int> includedUsage, IEnumerable<int> spendLimit, DateTime now)
    {
        IncludedUsageAlerts = Valid(includedUsage);
        SpendLimitAlerts = Valid(spendLimit);
        UpdatedAt = now;
    }

    /// <summary>The thresholds sorted, without repeats; anything else is refused (<c>400 invalid-threshold</c>).</summary>
    public static IReadOnlyList<int> Valid(IEnumerable<int> thresholds)
    {
        var list = thresholds.Distinct().Order().ToList();
        if (list.Any(t => !UsageAlert.Thresholds.Contains(t)))
            throw DomainException.Invalid("invalid-threshold",
                $"Usage alert thresholds are {string.Join(", ", UsageAlert.Thresholds)} (percent).");
        return list;
    }
}
