using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Jagveer.Platform.Runtime.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Billing;

/// <summary>
/// Reads a subscription from Stripe and records it on the workspace's billing row. Always the current state from
/// Stripe, never an event payload, so events can arrive in any order. Callers hold the billing row lock
/// (<see cref="IAccountsDbContext.WithLockedBillingAsync{T}"/>).
/// </summary>
public sealed class SubscriptionSync
{
    private readonly IBillingGateway _gateway;
    private readonly PriceBook _prices;
    private readonly BillingOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<SubscriptionSync> _logger;

    public SubscriptionSync(
        IBillingGateway gateway, PriceBook prices, IOptions<BillingOptions> options, TimeProvider time,
        ILogger<SubscriptionSync> logger)
    {
        _gateway = gateway;
        _prices = prices;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    /// <summary>Resolve every line before changing the billing row. A missing mapping keeps the webhook
    /// unacknowledged so Stripe can redeliver it once the operator repairs the catalog.</summary>
    public SubscriptionState Map(StripeSubscription subscription)
    {
        var items = new List<PlanItem>();
        string? onDemandItem = null;
        string? meterInterval = null;
        BillingInterval? interval = null;
        foreach (var item in subscription.Items)
        {
            if (_prices.IsOnDemand(item.Price))
            {
                if (_prices.Pinned && onDemandItem != null)
                    throw new BillingProviderException("A subscription has more than one metered line.");
                meterInterval = item.Price.Interval;
                onDemandItem = item.Id;
                continue;
            }
            if (_prices.ItemFor(item.Price) is not { } definition)
            {
                _logger.LogError(LogEvents.CorrectByHand, "Reconciliation required for subscription {SubscriptionId}, price {PriceId} ({LookupKey})",
                    subscription.Id, item.Price.Id, item.Price.LookupKey);
                throw new BillingProviderException("A subscription price needs reconciliation. No grants were replaced.");
            }
            if (_prices.Pinned && item.Quantity is < 1 or > 100_000)
                throw new BillingProviderException("The subscription has an invalid licensed quantity.");
            items.Add(new PlanItem(definition.Key, (int)Math.Clamp(item.Quantity, 1, 100_000)));
            interval ??= definition.Interval;
        }

        var status = SubscriptionStatuses.FromStripe(subscription.Status);
        if (_prices.Pinned && status.IsLive() && items.Count == 0)
            throw new BillingProviderException("A live subscription has no licensed lines.");
        if (_prices.Pinned && onDemandItem != null && (interval == null ||
            meterInterval != (interval == BillingInterval.Monthly ? "month" : "year")))
            throw new BillingProviderException("The metered line does not match the purchased interval.");
        if (items.Count > 0)
        {
            try
            {
                OfferSelection.Resolve(items, _prices.Catalog);
            }
            catch (DomainException ex)
            {
                _logger.LogError(LogEvents.CorrectByHand, ex, "Incompatible lines on subscription {SubscriptionId}", subscription.Id);
                throw new BillingProviderException("The subscription needs reconciliation.", inner: ex);
            }
        }
        var starts = subscription.Items.Select(i => i.CurrentPeriodStart).OfType<DateTime>().ToList();
        var ends = subscription.Items.Select(i => i.CurrentPeriodEnd).OfType<DateTime>().ToList();
        DateTime? end = ends.Count > 0 ? ends.Min() : null;
        return new SubscriptionState(
            subscription.Id,
            subscription.CustomerId,
            status,
            interval,
            items.OrderBy(i => i.Item, StringComparer.Ordinal).ToList(),
            onDemandItem,
            starts.Count > 0 ? starts.Max() : null,
            end,
            subscription.CancelAtPeriodEnd || subscription.CancelAt is { } at && end is { } e && at <= e,
            subscription.EndedAt);
    }

    /// <summary>The subscription's licensed items with their Stripe item IDs, for computing changes.</summary>
    public IReadOnlyList<PlanChanges.CurrentItem> CurrentItems(StripeSubscription subscription)
    {
        if (_prices.Pinned) Map(subscription);
        return subscription.Items
            .Where(i => !_prices.IsOnDemand(i.Price))
            .Select(i => (Item: i, Definition: _prices.ItemFor(i.Price)))
            .Where(x => x.Definition is not null)
            .Select(x => new PlanChanges.CurrentItem(x.Item.Id, x.Definition!, x.Item.Quantity))
            .ToList();
    }

    public (string ItemId, string PriceId)? OnDemandItem(StripeSubscription subscription)
    {
        if (_prices.Pinned) Map(subscription);
        return subscription.Items.FirstOrDefault(i => _prices.IsOnDemand(i.Price)) is { } item ? (item.Id, item.Price.Id) : null;
    }

    /// <summary>
    /// Re-reads <paramref name="subscriptionId"/> and records it when it belongs on this row. Returns the outcome
    /// (<c>applied</c>, <c>stale-subscription</c>, <c>duplicate-subscription</c>, <c>subscription-not-found</c>).
    /// </summary>
    public async Task<string> SyncAsync(
        WorkspaceBilling billing, string subscriptionId, CancellationToken cancellationToken, bool checkLatestInvoice = false)
    {
        await _prices.EnsureLoadedAsync(_gateway, cancellationToken);
        var subscription = await _gateway.GetSubscriptionAsync(subscriptionId, cancellationToken);
        if (subscription is null)
        {
            _logger.LogWarning("Stripe has no subscription {SubscriptionId} (workspace {WorkspaceId})", subscriptionId, billing.WorkspaceId);
            return "subscription-not-found";
        }
        var result = Apply(billing, subscription);
        // Checkout only paid for the first period. A delayed completion may be reading an unpaid renewal.
        if (checkLatestInvoice && result == "applied" && subscription.LatestInvoiceId is { } latest &&
            billing.CurrentPeriodEnd is { } end && (billing.PaidThrough is null || billing.PaidThrough < end))
            await RecordInvoiceAsync(billing, subscriptionId, latest, cancellationToken);
        return result;
    }

    internal async Task RecordInvoiceAsync(
        WorkspaceBilling billing, string subscriptionId, string invoiceId, CancellationToken cancellationToken)
    {
        var invoice = await _gateway.GetInvoiceAsync(invoiceId, cancellationToken);
        if (invoice?.PaidThrough(subscriptionId, billing.CurrentPeriodStart) is { } paid)
            billing.MarkPaidThrough(paid);
    }

    /// <summary>Records <paramref name="subscription"/> (already read from Stripe) when it belongs on this row.</summary>
    public string Apply(WorkspaceBilling billing, StripeSubscription subscription)
    {
        // The workspace's own customer decides: a subscription of another customer never lands on this row. Checked
        // before its prices are mapped, so another customer's lines never hold this workspace's webhooks for reconciliation.
        if (billing.StripeCustomerId is { } customer && customer != subscription.CustomerId)
        {
            _logger.LogError(LogEvents.CorrectByHand,
                "Subscription {SubscriptionId} belongs to customer {Customer}, not workspace {WorkspaceId}'s customer {Expected}; ignored",
                subscription.Id, subscription.CustomerId, billing.WorkspaceId, customer);
            return "customer-mismatch";
        }
        var state = Map(subscription);
        if (billing.StripeSubscriptionId is { } recorded && recorded != state.SubscriptionId)
        {
            if (billing.IsDuplicate(state))
                return "duplicate-subscription"; // the caller cancels and refunds it
            if (!state.Status.IsLive())
                return "stale-subscription";
        }

        // Saving queues the members' claim syncs (and raises the claim revision) only when entitlements changed.
        billing.ApplySubscription(state, _time.GetUtcNow().UtcDateTime, _options.PastDueGracePeriod);
        return "applied";
    }
}
