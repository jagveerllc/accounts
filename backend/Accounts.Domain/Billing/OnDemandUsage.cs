using Accounts.Domain.Common;

namespace Accounts.Domain.Billing;

/// <summary>
/// Billable on-demand usage of one workspace in one usage period. Charges add to <see cref="BilledMicros"/> in the
/// same transaction (under the ledger lock); the meter worker reports it to Stripe in whole cents.
/// </summary>
public sealed class OnDemandPeriod
{
    public const long MicrosPerCent = 10_000;

    private OnDemandPeriod()
    {
    }

    public string WorkspaceId { get; private set; } = string.Empty;

    public DateTime PeriodStart { get; private set; }

    public DateTime PeriodEnd { get; private set; }

    /// <summary>Billable on-demand usage (within the spend limit) charged in this period.</summary>
    public long BilledMicros { get; private set; }

    /// <summary>Cents already turned into meter event reports (sent or waiting to be sent).</summary>
    public long QueuedCents { get; private set; }

    /// <summary>When the meter's total for the period was compared with <see cref="QueuedCents"/>.</summary>
    public DateTime? ReconciledAt { get; private set; }

    /// <summary>The meter's total for the period at reconciliation, in cents.</summary>
    public long? MeterCents { get; private set; }

    public uint Version { get; private set; }

    public static OnDemandPeriod Create(string workspaceId, DateTime periodStart, DateTime periodEnd) =>
        new() { WorkspaceId = workspaceId, PeriodStart = periodStart, PeriodEnd = periodEnd };

    public void Add(long billedMicros)
    {
        BilledMicros += billedMicros;
        Version++;
    }

    /// <summary>Whole cents billed so far. The final fraction of a cent in a period isn't billed.</summary>
    public long BilledCents => BilledMicros / MicrosPerCent;

    /// <summary>The next meter event: the cents not queued yet, or null when there is nothing new.</summary>
    public MeterEventReport? QueueReport(DateTime now)
    {
        var target = BilledCents;
        if (target <= QueuedCents)
            return null;
        var report = MeterEventReport.Create(this, target - QueuedCents, target, now);
        QueuedCents = target;
        Version++;
        return report;
    }

    public void Reconcile(long meterCents, DateTime now)
    {
        MeterCents = meterCents;
        ReconciledAt = now;
        Version++;
    }
}

/// <summary>
/// One meter event to send to Stripe: whole cents of on-demand usage for a workspace's period. Created before it is
/// sent (the durable record), sent with <see cref="Identifier"/> so Stripe drops duplicates, and marked
/// <see cref="ReportedAt"/> once Stripe accepted it. Failures back off and retry.
/// </summary>
public sealed class MeterEventReport
{
    private MeterEventReport()
    {
    }

    /// <summary>Unique per workspace, period and cumulative total, so retries reuse it.</summary>
    public string Identifier { get; private set; } = string.Empty;

    public string WorkspaceId { get; private set; } = string.Empty;

    public DateTime PeriodStart { get; private set; }

    public long Cents { get; private set; }

    /// <summary>The event's time: inside the period, so Stripe bills it on that period's invoice.</summary>
    public DateTime Timestamp { get; private set; }

    public DateTime CreatedAt { get; private set; }

    public DateTime? ReportedAt { get; private set; }

    /// <summary>Set when the report can never be sent (for example older than Stripe accepts).</summary>
    public DateTime? AbandonedAt { get; private set; }

    public int Attempts { get; private set; }

    public DateTime NextAttemptAt { get; private set; }

    public string? LastError { get; private set; }

    internal static MeterEventReport Create(OnDemandPeriod period, long cents, long cumulativeCents, DateTime now) =>
        new()
        {
            Identifier = $"od_{period.WorkspaceId}_{period.PeriodStart:yyyyMMddHHmmss}_{cumulativeCents}",
            WorkspaceId = period.WorkspaceId,
            PeriodStart = period.PeriodStart,
            Cents = cents,
            Timestamp = now < period.PeriodEnd ? now : period.PeriodEnd.AddSeconds(-1),
            CreatedAt = now,
            NextAttemptAt = now
        };

    public bool IsPending => ReportedAt is null && AbandonedAt is null;

    public void MarkReported(DateTime now)
    {
        ReportedAt = now;
        LastError = null;
    }

    public void RecordFailure(string error, DateTime nextAttemptAt)
    {
        Attempts++;
        LastError = StoredText.Clip(error, 500);
        NextAttemptAt = nextAttemptAt;
    }

    public void Abandon(string reason, DateTime now)
    {
        AbandonedAt = now;
        LastError = StoredText.Clip(reason, 500);
    }
}
