using Accounts.Domain.Common;

namespace Accounts.Domain.Usage;

/// <summary>What a usage alert is about.</summary>
public enum UsageAlertKind
{
    /// <summary>The share of the period's included usage that is used.</summary>
    IncludedUsage,

    /// <summary>The share of the on-demand spend limit that is billed this period.</summary>
    SpendLimit
}

/// <summary>
/// An email to a workspace's Owners and Admins that its usage passed a threshold this period (saas-design.md 12.5):
/// 50 %, 80 % or 100 % of its included usage, or of its on-demand spend limit. One row per workspace, period, kind and
/// threshold (a unique index), recorded in the ledger's transaction when a charge passes the threshold, so each alert
/// is sent at most once a period; the usage alert worker sends it to the Owners and Admins whose notification
/// preferences ask for it (<see cref="Covers"/>).
/// </summary>
public sealed class UsageAlert
{
    /// <summary>The thresholds, in percent, in the order they are passed.</summary>
    public static readonly IReadOnlyList<int> Thresholds = [50, 80, 100];

    /// <summary>The thresholds people get when they haven't chosen (Accounts' <c>NotificationPreferences</c>).</summary>
    public static readonly IReadOnlyList<int> DefaultThresholds = [80, 100];

    /// <summary>How long an unsent alert is still worth sending; after that it is dropped.</summary>
    public static readonly TimeSpan SendWindow = TimeSpan.FromDays(2);

    /// <summary>Failed sends are retried this many times.</summary>
    public const int MaxAttempts = 8;

    private UsageAlert()
    {
    }

    public long Id { get; private set; }

    public string WorkspaceId { get; private set; } = string.Empty;

    public DateTime PeriodStart { get; private set; }

    public DateTime PeriodEnd { get; private set; }

    public UsageAlertKind Kind { get; private set; }

    /// <summary>50, 80 or 100.</summary>
    public int Threshold { get; private set; }

    /// <summary>What was used (included usage) or billed (spend limit) when the threshold was passed.</summary>
    public long UsedMicros { get; private set; }

    /// <summary>The included usage granted, or the spend limit, at that moment.</summary>
    public long LimitMicros { get; private set; }

    public DateTime CreatedAt { get; private set; }

    public DateTime NextAttemptAt { get; private set; }

    public int Attempts { get; private set; }

    /// <summary>When the email went out; null while it is due.</summary>
    public DateTime? SentAt { get; private set; }

    /// <summary>How many people it went to.</summary>
    public int Recipients { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>Set when the alert was given up: too old, failed too often, or nobody to send it to.</summary>
    public DateTime? DroppedAt { get; private set; }

    public bool IsDue => SentAt is null && DroppedAt is null;

    public static UsageAlert Create(
        string workspaceId, DateTime periodStart, DateTime periodEnd, UsageAlertKind kind, int threshold,
        long usedMicros, long limitMicros, DateTime now) => new()
        {
            WorkspaceId = workspaceId,
            PeriodStart = periodStart,
            PeriodEnd = periodEnd,
            Kind = kind,
            Threshold = threshold,
            UsedMicros = usedMicros,
            LimitMicros = limitMicros,
            CreatedAt = now,
            NextAttemptAt = now
        };

    /// <summary>
    /// The thresholds passed by going from <paramref name="before"/> to <paramref name="after"/> out of
    /// <paramref name="limit"/>: each threshold <c>t</c> with <c>before &lt; t% of limit &lt;= after</c>. None
    /// when there is no limit (0 or less).
    /// </summary>
    public static IEnumerable<int> Passed(long before, long after, long limit)
    {
        if (limit <= 0 || after <= before)
            yield break;
        foreach (var threshold in Thresholds)
        {
            // The usage at which the threshold is reached, rounded up to a whole micro-dollar.
            var at = (long)Math.Ceiling(limit * (decimal)threshold / 100);
            if (before < at && after >= at)
                yield return threshold;
        }
    }

    /// <summary>
    /// Whether someone who wants the thresholds <paramref name="wanted"/> gets the alert at <paramref name="threshold"/>,
    /// when the highest alert recorded before it in the same period and kind was at <paramref name="previous"/> (0 for
    /// none): it stands for every threshold above <paramref name="previous"/> up to its own, because a charge that
    /// passes several records only the highest. Someone who wants 50 % gets the 80 % alert when usage jumped past both.
    /// </summary>
    public static bool Covers(IEnumerable<int> wanted, int previous, int threshold) =>
        wanted.Any(t => t > previous && t <= threshold);

    public void MarkSent(int recipients, DateTime now)
    {
        SentAt = now;
        Recipients = recipients;
        LastError = null;
        Attempts++;
    }

    /// <summary>Schedules another attempt with backoff (1, 2, 4, ... minutes), or drops it after <see cref="MaxAttempts"/>.</summary>
    public void Failed(string error, DateTime now)
    {
        Attempts++;
        LastError = StoredText.Clip(error, 500);
        if (Attempts >= MaxAttempts)
            DroppedAt = now;
        else
            NextAttemptAt = now + TimeSpan.FromMinutes(Math.Pow(2, Attempts - 1));
    }

    public void Drop(string reason, DateTime now)
    {
        LastError = reason;
        DroppedAt = now;
    }
}
