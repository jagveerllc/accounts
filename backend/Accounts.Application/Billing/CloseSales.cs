using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Domain.Billing;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Accounts.Application.Billing;

/// <summary>
/// Stop future charges when the operator closes an instance to sales. A retired price by itself is
/// different, it can grandfather a paying subscriber. Webhooks still reconcile captured orders.
/// </summary>
public sealed record CloseSalesCommand(int BatchSize = 50) : IRequest<int>;

public sealed class CloseSalesHandler(IAccountsDbContext db, ProductCatalog catalog, IBillingGateway gateway,
    SubscriptionSync sync, TimeProvider clock, ILogger<CloseSalesHandler> logger)
    : IRequestHandler<CloseSalesCommand, int>
{
    public async Task<int> Handle(CloseSalesCommand request, CancellationToken ct)
    {
        if (!catalog.Billing.Items.Values.Any(p => p.SalesClosed)) return 0;
        // The subscription snapshot is JSON. Page by the stable workspace key and only lock affected rows.
        string? after = null;
        var count = 0;
        while (count < request.BatchSize)
        {
            var rows = await db.WorkspaceBillings.AsNoTracking()
                .Where(b => (b.StripeSubscriptionId != null || b.CheckoutSessionId != null) &&
                    (after == null || string.Compare(b.WorkspaceId, after) > 0))
                .OrderBy(b => b.WorkspaceId).Take(200).ToListAsync(ct);
            if (rows.Count == 0) break;
            after = rows[^1].WorkspaceId;
            foreach (var row in rows.Where(NeedsClosure))
            {
                try
                {
                    if (await db.WithLockedBillingAsync(row.WorkspaceId, b => CloseAsync(b, ct), ct))
                        count++;
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    logger.LogError(e, "Could not close sales for {WorkspaceId}. Retrying before renewal", row.WorkspaceId);
                }
                finally
                {
                    db.ClearChanges();
                }
                if (count >= request.BatchSize) break;
            }
        }
        return count;
    }

    private List<PlanItem> Renewable(IReadOnlyList<PlanItem> items)
    {
        var renewable = items.Where(line => !catalog.Billing.IsClosed(line)).ToList();
        renewable.RemoveAll(i => catalog.Billing.FindItem(i.Item) is { AddOn: true } addon &&
            !renewable.Any(other => addon.CompatibleWith.Contains(other.Item)));
        return renewable;
    }

    private bool OpenCheckout(WorkspaceBilling row) =>
        row.CheckoutSessionId != null && row.CheckoutKey is { } key &&
        key.LastIndexOf('x') is > 0 and var end && catalog.Billing.FindItem(key[..end])?.SalesClosed == true;

    private bool NeedsClosure(WorkspaceBilling row) =>
        OpenCheckout(row) || row.HasLiveSubscription && !row.CancelAtPeriodEnd &&
            catalog.Billing.AnyClosed(row.RenewingItems);

    private async Task<bool> CloseAsync(WorkspaceBilling billing, CancellationToken ct)
    {
        if (!NeedsClosure(billing)) return false;
        if (OpenCheckout(billing) && await gateway.ExpireCheckoutSessionAsync(billing.CheckoutSessionId!, ct))
            billing.ClearCheckout();

        if (billing.StripeSubscriptionId is { } subscription && billing.HasLiveSubscription &&
            !billing.CancelAtPeriodEnd && catalog.Billing.AnyClosed(billing.RenewingItems))
        {
            if (await sync.SyncAsync(billing, subscription, ct) != "applied")
                throw new BillingProviderException("Cannot verify the subscription being closed.");
            if (billing.HasLiveSubscription && !billing.CancelAtPeriodEnd)
            {
                var target = billing.RenewingItems;
                var retained = Renewable(target);
                // Closing the replacement a customer had scheduled must not cancel a still-open
                // plan. Keep their current eligible prices and discard the impossible switch.
                if (retained.Count == 0 && billing.PendingItems != null)
                    retained = Renewable(billing.Items);
                if (retained.Count == 0 && target.Count > 0)
                {
                    // Only cancel the aggregate when no other items need to renew.
                    var updated = await gateway.UpdateSubscriptionAsync(subscription,
                        new SubscriptionUpdate([], "none", CancelAtPeriodEnd: true,
                            IdempotencyKey: $"close-{billing.WorkspaceId}-{billing.CurrentPeriodEnd?.Ticks}-{catalog.Revision}"), ct);
                    if (sync.Apply(billing, updated) != "applied" || !billing.CancelAtPeriodEnd)
                        throw new BillingProviderException("The provider did not confirm cancellation.");
                    billing.ClearPending();
                }
                else if (retained.SequenceEqual(billing.Items))
                    billing.ClearPending();
                else if (!retained.SequenceEqual(target))
                {
                    OfferSelection.Resolve(retained, catalog);
                    // The existing decrease worker removes the lines before renewal, retaining paid
                    // coverage through the exact period end. Never reprice or replace a bundle here.
                    billing.SetPending(retained, "instance-policy", clock.GetUtcNow().UtcDateTime);
                }
            }
        }
        await db.SaveChangesAsync(ct);
        return true;
    }
}
