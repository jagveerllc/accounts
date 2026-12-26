using Accounts.Domain.Common;

namespace Accounts.Domain.Billing;

/// <summary>Why a subscription is refunded and cancelled.</summary>
public enum UnwantedSubscriptionReason
{
    /// <summary>A second live subscription for a workspace (two checkouts at once).</summary>
    Duplicate,

    /// <summary>A subscription that started after its workspace was deleted (a checkout paid after the deletion).</summary>
    DeletedWorkspace
}

/// <summary>
/// A subscription the workspace mustn't have (<see cref="UnwantedSubscriptionReason"/>): a second live one, or one
/// that started after the workspace was deleted. It is recorded before anything is asked of Stripe, then its latest
/// payment is refunded and it is cancelled, retried with backoff until both are done.
/// </summary>
public sealed class DuplicateSubscription
{
    private DuplicateSubscription()
    {
    }

    public string SubscriptionId { get; private set; } = string.Empty;

    public string WorkspaceId { get; private set; } = string.Empty;

    public DateTime DetectedAt { get; private set; }

    public UnwantedSubscriptionReason Reason { get; private set; }

    /// <summary>When the refund step finished (whether or not there was a payment to refund).</summary>
    public DateTime? RefundedAt { get; private set; }

    /// <summary>A payment was refunded.</summary>
    public bool Refunded { get; private set; }

    public DateTime? CanceledAt { get; private set; }

    public int Attempts { get; private set; }

    public DateTime NextAttemptAt { get; private set; }

    public string? LastError { get; private set; }

    public bool IsResolved => RefundedAt is not null && CanceledAt is not null;

    public static DuplicateSubscription Detect(
        string subscriptionId, string workspaceId, DateTime now,
        UnwantedSubscriptionReason reason = UnwantedSubscriptionReason.Duplicate) =>
        new() { SubscriptionId = subscriptionId, WorkspaceId = workspaceId, DetectedAt = now, NextAttemptAt = now, Reason = reason };

    public void MarkRefunded(bool refunded, DateTime now)
    {
        RefundedAt = now;
        Refunded = refunded;
    }

    public void MarkCanceled(DateTime now)
    {
        CanceledAt = now;
        LastError = null;
    }

    public void RecordFailure(string error, DateTime nextAttemptAt)
    {
        Attempts++;
        LastError = StoredText.Clip(error, 500);
        NextAttemptAt = nextAttemptAt;
    }
}
