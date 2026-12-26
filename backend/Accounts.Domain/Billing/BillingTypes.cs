namespace Accounts.Domain.Billing;

/// <summary>How often a plan renews (saas-design.md 12.2: Monthly or Yearly).</summary>
public enum BillingInterval
{
    Monthly,
    Yearly
}

/// <summary>A Stripe subscription's status, as the control plane tracks it.</summary>
public enum SubscriptionStatus
{
    /// <summary>No subscription.</summary>
    None,

    /// <summary>The first payment hasn't succeeded yet.</summary>
    Incomplete,

    /// <summary>The first payment never succeeded; the subscription is gone.</summary>
    IncompleteExpired,

    Trialing,

    Active,

    /// <summary>A renewal payment failed. Entitlements stay for the grace period (<c>Billing:PastDueGracePeriod</c>).</summary>
    PastDue,

    /// <summary>Retries ran out and the invoice stays open. Free.</summary>
    Unpaid,

    /// <summary>Ended. Free.</summary>
    Canceled,

    Paused
}

public static class SubscriptionStatuses
{
    public static SubscriptionStatus FromStripe(string? status) => status switch
    {
        "incomplete" => SubscriptionStatus.Incomplete,
        "incomplete_expired" => SubscriptionStatus.IncompleteExpired,
        "trialing" => SubscriptionStatus.Trialing,
        "active" => SubscriptionStatus.Active,
        "past_due" => SubscriptionStatus.PastDue,
        "unpaid" => SubscriptionStatus.Unpaid,
        "canceled" => SubscriptionStatus.Canceled,
        "paused" => SubscriptionStatus.Paused,
        _ => SubscriptionStatus.None
    };

    /// <summary>
    /// The subscription still exists in Stripe, so the workspace can't start a second one (changes go through the
    /// existing subscription instead).
    /// </summary>
    public static bool IsLive(this SubscriptionStatus status) =>
        status is not (SubscriptionStatus.None or SubscriptionStatus.Canceled or SubscriptionStatus.IncompleteExpired);
}

/// <summary>
/// One line of a plan: a catalog item (named by its Stripe price lookup key, for example <c>chaox_team_monthly</c>)
/// and its quantity (seats on the Team tier, 1 on Pro).
/// </summary>
public sealed record PlanItem(string Item, int Quantity);

/// <summary>
/// A subscription as read from Stripe, already mapped to catalog items. The control plane always re-reads the
/// subscription instead of trusting event payloads, so applying the newest state is order-independent.
/// </summary>
/// <param name="Items">Licensed items (product, All Apps), mapped to catalog items. The metered on-demand item isn't here.</param>
/// <param name="OnDemandItemId">The subscription item of the metered on-demand price, when attached.</param>
/// <param name="EndedAt">When the subscription ended (Stripe's <c>ended_at</c>), for a cancelled or expired one.</param>
public sealed record SubscriptionState(
    string SubscriptionId,
    string CustomerId,
    SubscriptionStatus Status,
    BillingInterval? Interval,
    IReadOnlyList<PlanItem> Items,
    string? OnDemandItemId,
    DateTime? CurrentPeriodStart,
    DateTime? CurrentPeriodEnd,
    bool CancelAtPeriodEnd,
    DateTime? EndedAt = null);
