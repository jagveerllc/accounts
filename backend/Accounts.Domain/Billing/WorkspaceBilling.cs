using Accounts.Domain.Common;

namespace Accounts.Domain.Billing;

/// <summary>
/// A workspace's billing state, one row per workspace that ever touched billing:
/// <list type="bullet">
/// <item>its Stripe customer (one per workspace, created lazily) and subscription (at most one live);</item>
/// <item>the subscription as last read from Stripe: status, items, period, cancel-at-period-end;</item>
/// <item>a pending change (decreases take effect at renewal, saas-design.md 12.5), and the higher items kept until the period
/// end once a pending change has been applied to Stripe just before renewal;</item>
/// <item>on-demand usage: on or off, and the spend limit per period.</item>
/// </list>
/// Entitlements come from here (<c>PlanCalculator</c>). <see cref="Version"/> is the concurrency token.
/// </summary>
public sealed class WorkspaceBilling
{
    /// <summary>Largest spend limit: 100,000 USD per period.</summary>
    public const long MaxSpendLimitMicros = 100_000 * Money.MicrosPerUsd;

    private WorkspaceBilling()
    {
    }

    public string WorkspaceId { get; private set; } = string.Empty;

    public string? StripeCustomerId { get; private set; }

    public string? StripeSubscriptionId { get; private set; }

    public SubscriptionStatus Status { get; private set; }

    public BillingInterval? Interval { get; private set; }

    /// <summary>The subscription's licensed items as Stripe has them now.</summary>
    public IReadOnlyList<PlanItem> Items { get; private set; } = [];

    public string? OnDemandItemId { get; private set; }

    public DateTime? CurrentPeriodStart { get; private set; }

    public DateTime? CurrentPeriodEnd { get; private set; }

    public bool CancelAtPeriodEnd { get; private set; }

    /// <summary>When the subscription became past due; entitlements stay until this plus the grace period.</summary>
    public DateTime? PastDueSince { get; private set; }

    /// <summary>The items the subscription changes to at renewal (a decrease), or null.</summary>
    public IReadOnlyList<PlanItem>? PendingItems { get; private set; }

    /// <summary>What the next period bills for: the scheduled change if there is one, else the current items.</summary>
    public IReadOnlyList<PlanItem> RenewingItems => PendingItems ?? Items;

    public DateTime? PendingRequestedAt { get; private set; }

    /// <summary>
    /// When the pending change takes effect: the period end when it was requested. The worker applies it by this
    /// time, even if Stripe has already renewed (then with prorations, which credit the difference).
    /// </summary>
    public DateTime? PendingEffectiveAt { get; private set; }

    public string? PendingRequestedBy { get; private set; }

    /// <summary>
    /// Items paid for until <see cref="RetainedUntil"/>: a pending decrease is applied to Stripe shortly before the
    /// period ends, and entitlements keep the higher value until the period actually ends.
    /// </summary>
    public IReadOnlyList<PlanItem>? RetainedItems { get; private set; }

    public DateTime? RetainedUntil { get; private set; }

    /// <summary>
    /// The start of the period the retained items were paid for. While they are kept, usage stays in that period, even
    /// though Stripe may already have started the next one (an interval change moves Stripe's billing anchor).
    /// </summary>
    public DateTime? RetainedPeriodStart { get; private set; }

    /// <summary>The open subscription Checkout Session (one per workspace), reused or expired by the next checkout.</summary>
    public string? CheckoutSessionId { get; private set; }

    public string? CheckoutSessionUrl { get; private set; }

    /// <summary>What the open session buys (item and seats), so the same request reuses it.</summary>
    public string? CheckoutKey { get; private set; }

    public DateTime? CheckoutExpiresAt { get; private set; }

    /// <summary>
    /// The end of the latest period the subscription paid for: from a paid renewal or first invoice
    /// (<c>billing_reason</c> <c>subscription_cycle</c> or <c>subscription_create</c>), a paid Checkout Session, or an
    /// interval change charged at once. Proration and manual invoices don't move it. A past-due subscription whose
    /// current period ends after this hasn't paid for it, whatever order the events came in.
    /// </summary>
    public DateTime? PaidThrough { get; private set; }

    /// <summary>A full refund verified against every licensed line of this subscription period.</summary>
    public DateTime? RefundedPeriodStart { get; private set; }
    public DateTime? RefundedPeriodEnd { get; private set; }

    public bool PeriodRefunded() => RefundedPeriodStart != null && RefundedPeriodEnd != null &&
        RefundedPeriodStart == CurrentPeriodStart && RefundedPeriodEnd == CurrentPeriodEnd;

    public void RefundCurrentPeriod()
    {
        if (CurrentPeriodStart == null || CurrentPeriodEnd == null || StripeSubscriptionId == null)
            throw new InvalidOperationException("A refund requires a subscription period.");
        RefundedPeriodStart = CurrentPeriodStart;
        RefundedPeriodEnd = CurrentPeriodEnd;
        Version++;
    }

    /// <summary>Recompute the serving deadlines in this transaction after a scheduled boundary.</summary>
    public void RecheckServingDeadlines() => Version++;

    /// <summary>
    /// When the subscription ended (cancelled or expired): Stripe's <c>ended_at</c>, or when this row first saw it
    /// ended. Free's usage period starts here, even when Stripe ended it before the period's end.
    /// </summary>
    public DateTime? EndedAt { get; private set; }

    /// <summary>On only while the subscription has the metered item (<see cref="OnDemandItemId"/>) that bills the usage.</summary>
    public bool OnDemandEnabled { get; private set; }

    public long SpendLimitMicros { get; private set; }

    public DateTime? SyncedAt { get; private set; }

    /// <summary>
    /// The next moment entitlements change without a Stripe event (the past-due grace period or the retained
    /// items run out, or a subscription set to cancel reaches its period end), so the worker can refresh the claims
    /// then.
    /// </summary>
    public DateTime? NextEntitlementChangeAt { get; private set; }

    /// <summary>
    /// When the Stripe customer of the deleted workspace was deleted (its name, email and payment methods);
    /// <see cref="StripeCustomerId"/> stays, so its late events still find the workspace.
    /// </summary>
    public DateTime? CustomerDeletedAt { get; private set; }

    /// <summary>When to look again whether the deleted workspace's customer can be deleted (something was still owed or due).</summary>
    public DateTime? CustomerCheckAt { get; private set; }

    public uint Version { get; private set; }

    public static WorkspaceBilling Create(string workspaceId) =>
        new() { WorkspaceId = workspaceId, Status = SubscriptionStatus.None };

    public bool HasLiveSubscription => StripeSubscriptionId is not null && Status.IsLive();

    public void SetCustomer(string customerId)
    {
        if (StripeCustomerId == customerId)
            return;
        StripeCustomerId = customerId;
        Version++;
    }

    /// <summary>
    /// True when <paramref name="state"/> is another live subscription than the live one already recorded
    /// (a second checkout raced the first). It isn't applied; someone has to cancel and refund it.
    /// </summary>
    public bool IsDuplicate(SubscriptionState state) =>
        HasLiveSubscription && StripeSubscriptionId != state.SubscriptionId && state.Status.IsLive();

    /// <summary>Records the subscription as Stripe has it now.</summary>
    public void ApplySubscription(SubscriptionState state, DateTime now, TimeSpan gracePeriod)
    {
        if (IsDuplicate(state))
            throw new InvalidOperationException("Another live subscription is already recorded for this workspace.");
        if (StripeSubscriptionId != state.SubscriptionId)
        {
            // A new subscription (the first, or one after the previous ended) starts clean.
            PendingItems = null;
            PendingRequestedAt = null;
            PendingRequestedBy = null;
            PendingEffectiveAt = null;
            RetainedItems = null;
            RetainedUntil = null;
            RetainedPeriodStart = null;
            PastDueSince = null;
            RefundedPeriodStart = null;
            RefundedPeriodEnd = null;
            // What the old subscription paid for says nothing about the new one, and its on-demand usage isn't agreed to.
            PaidThrough = null;
            OnDemandEnabled = false;
        }

        EndedAt = state.Status.IsLive()
            ? null
            : state.EndedAt ?? (StripeSubscriptionId == state.SubscriptionId ? EndedAt : null) ?? now;
        StripeSubscriptionId = state.SubscriptionId;
        StripeCustomerId ??= state.CustomerId;
        PastDueSince = state.Status == SubscriptionStatus.PastDue ? PastDueSince ?? now : null;
        Status = state.Status;
        Interval = state.Interval ?? Interval;
        Items = state.Items;
        OnDemandItemId = state.OnDemandItemId;
        CurrentPeriodStart = state.CurrentPeriodStart;
        CurrentPeriodEnd = state.CurrentPeriodEnd;
        CancelAtPeriodEnd = state.CancelAtPeriodEnd;
        if (!state.Status.IsLive())
        {
            PendingItems = null;
            PendingRequestedAt = null;
            PendingRequestedBy = null;
            PendingEffectiveAt = null;
            RetainedItems = null;
            RetainedUntil = null;
            RetainedPeriodStart = null;
            OnDemandItemId = null;
        }
        // Without the metered item Stripe would never bill the usage. The spend limit stays, as the suggestion for next time.
        if (OnDemandItemId is null)
            OnDemandEnabled = false;
        SyncedAt = now;
        UpdateNextEntitlementChange(now, gracePeriod);
        Version++;
    }

    /// <summary>Stores a decrease that takes effect at the end of the current period.</summary>
    public void SetPending(IReadOnlyList<PlanItem> items, string accountId, DateTime now)
    {
        if (CurrentPeriodEnd is not { } end)
            throw new InvalidOperationException("A pending change needs a current period.");
        PendingItems = items;
        PendingRequestedAt = now;
        PendingRequestedBy = accountId;
        PendingEffectiveAt = end;
        Version++;
    }

    public void ClearPending()
    {
        PendingItems = null;
        PendingRequestedAt = null;
        PendingRequestedBy = null;
        PendingEffectiveAt = null;
        Version++;
    }

    /// <summary>
    /// Keeps <paramref name="items"/> (the higher, paid-for items) as entitlements, and their period
    /// (<paramref name="periodStart"/> to <paramref name="until"/>) as the usage period, until <paramref name="until"/>.
    /// </summary>
    public void Retain(IReadOnlyList<PlanItem> items, DateTime periodStart, DateTime until, DateTime now, TimeSpan gracePeriod)
    {
        RetainedItems = items;
        RetainedPeriodStart = periodStart;
        RetainedUntil = until;
        UpdateNextEntitlementChange(now, gracePeriod);
        Version++;
    }

    /// <summary>The retained items already keep everything the current ones include, until <paramref name="until"/>.</summary>
    public bool RetainsUntil(DateTime until) =>
        RetainedUntil == until && RetainedItems is { } kept &&
        Items.All(i => kept.Any(k => k.Item == i.Item && k.Quantity >= i.Quantity));

    /// <summary>Records the open subscription Checkout Session.</summary>
    public void OpenCheckout(string sessionId, string url, string key, DateTime expiresAt)
    {
        CheckoutSessionId = sessionId;
        CheckoutSessionUrl = url;
        CheckoutKey = key;
        CheckoutExpiresAt = expiresAt;
        Version++;
    }

    public void MarkCustomerDeleted(DateTime now)
    {
        CustomerDeletedAt = now;
        CustomerCheckAt = null;
        Version++;
    }

    public void PostponeCustomerCheck(DateTime until)
    {
        CustomerCheckAt = until;
        Version++;
    }

    public void ClearCheckout()
    {
        if (CheckoutSessionId is null)
            return;
        CheckoutSessionId = null;
        CheckoutSessionUrl = null;
        CheckoutKey = null;
        CheckoutExpiresAt = null;
        Version++;
    }

    /// <summary>Records that a paid invoice covers service until <paramref name="periodEnd"/> (never moves back).</summary>
    public void MarkPaidThrough(DateTime periodEnd)
    {
        if (PaidThrough >= periodEnd)
            return;
        PaidThrough = periodEnd;
        Version++;
    }

    /// <summary>
    /// The subscription ended (for example cancelled for non-payment) in a period it never paid for. Until that
    /// period's end, nothing granted for it beyond what was used is given back.
    /// </summary>
    public bool EndedUnpaidAt(DateTime now) =>
        StripeSubscriptionId is not null && Status is SubscriptionStatus.Canceled or SubscriptionStatus.IncompleteExpired &&
        CurrentPeriodEnd is { } end && now < end && (PaidThrough is not { } paid || paid < end);

    /// <summary>Where Free's usage begins after the subscription ended: when it ended, or its period end if earlier.</summary>
    public DateTime? FreeStartsAt =>
        Status.IsLive() || StripeSubscriptionId is null
            ? null
            : EndedAt is { } ended && (CurrentPeriodEnd is not { } end || ended < end) ? ended : CurrentPeriodEnd;

    /// <summary>
    /// The current period's invoice failed and isn't paid: Stripe says past due or unpaid, and no paid invoice covers
    /// the current period.
    /// </summary>
    public bool CurrentPeriodUnpaid =>
        Status is SubscriptionStatus.PastDue or SubscriptionStatus.Unpaid &&
        (PaidThrough is not { } paid || CurrentPeriodEnd is not { } end || paid < end);

    /// <summary>
    /// Active, but the current period isn't paid yet: after a renewal Stripe keeps the invoice as a draft for about an
    /// hour before charging it. Plan changes wait for the payment, so a change in that hour (an interval switch that
    /// starts a new, paid period, for example) can't make an unpaid period look paid.
    /// </summary>
    public bool AwaitingPeriodPayment =>
        Status == SubscriptionStatus.Active && CurrentPeriodEnd is { } end && (PaidThrough is not { } paid || paid < end);

    /// <summary>A renewal failure cannot cut short the previous, already paid offer.</summary>
    public bool RetainsPaidAccess(DateTime now) =>
        RetainedItems is { Count: > 0 } && RetainedUntil is { } until && until > now &&
        PaidThrough >= until && !PeriodRefunded() && !CancelledAt(now);

    public void SetOnDemand(bool enabled, long spendLimitMicros)
    {
        if (spendLimitMicros is < 0 or > MaxSpendLimitMicros)
            throw DomainException.Invalid("invalid-spend-limit",
                $"The spend limit is 0 to {Money.FormatUsd(MaxSpendLimitMicros)} USD per period.");
        if (enabled && OnDemandItemId is null)
            throw new InvalidOperationException("On-demand usage needs the subscription's metered item.");
        OnDemandEnabled = enabled;
        SpendLimitMicros = spendLimitMicros;
        Version++;
    }

    /// <summary>When the past-due grace period ends, or null when the subscription isn't past due.</summary>
    public DateTime? GraceEndsAt(TimeSpan gracePeriod) =>
        Status == SubscriptionStatus.PastDue && PastDueSince is { } since ? since + gracePeriod : null;

    /// <summary>
    /// The period end of a live subscription set to cancel there, or null. Its plan ends at that moment, not when
    /// Stripe's <c>customer.subscription.deleted</c> arrives (Stripe retries it for days); a deliberate cancellation
    /// gets no grace period.
    /// </summary>
    public DateTime? CancelsAt => HasLiveSubscription && CancelAtPeriodEnd ? CurrentPeriodEnd : null;

    /// <summary>The subscription was set to cancel at its period end, and that moment has come.</summary>
    public bool CancelledAt(DateTime now) => CancelsAt is { } end && end <= now;

    /// <summary>
    /// When the plan ended, or null while it runs: the period end of a subscription set to cancel there once that
    /// moment has come (also before Stripe's deletion event arrives), or when Stripe ended it
    /// (<see cref="FreeStartsAt"/>). An ended subscription can't be resumed; the workspace subscribes again.
    /// </summary>
    public DateTime? EndedOn(DateTime now) =>
        CancelledAt(now) ? CancelsAt
        : StripeSubscriptionId is not null && Status is SubscriptionStatus.Canceled or SubscriptionStatus.IncompleteExpired ? FreeStartsAt
        : null;

    /// <summary>
    /// Moves <see cref="NextEntitlementChangeAt"/> to the next time-based change after <paramref name="now"/>. Nothing
    /// after <see cref="CancelsAt"/> counts: the plan has ended by then.
    /// </summary>
    public void UpdateNextEntitlementChange(DateTime now, TimeSpan gracePeriod)
    {
        var cancelsAt = CancelsAt;
        var candidates = new[] { GraceEndsAt(gracePeriod), RetainedUntil, cancelsAt }
            .Where(t => t is { } at && at > now && (cancelsAt is not { } end || at <= end))
            .Select(t => t!.Value)
            .ToList();
        var next = candidates.Count == 0 ? (DateTime?)null : candidates.Min();
        if (next == NextEntitlementChangeAt)
            return;
        NextEntitlementChangeAt = next;
        Version++;
    }
}
