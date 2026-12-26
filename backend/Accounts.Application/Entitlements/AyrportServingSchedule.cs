using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Domain.Billing;

namespace Accounts.Application.Entitlements;

/// <summary>
/// When a workspace's paid publishing right (Ayrport's) covers serving, from its billing row. The entitlement API's
/// <c>canServe</c> and <c>paidThrough</c> and the serving-loss feed all follow this one rule:
/// <list type="bullet">
/// <item>A paid invoice covers it until <see cref="WorkspaceBilling.PaidThrough"/> (exclusive).</item>
/// <item>So does a renewal whose invoice Stripe still holds as a draft, about an hour after the period starts
/// (<see cref="WorkspaceBilling.AwaitingPeriodPayment"/>): until the current period's end, as the account center treats
/// that hour. A failed payment ends it at once: unlike the other products' plans there is no past-due grace.</item>
/// <item>A subscription set to cancel ends it at its period end (<see cref="WorkspaceBilling.CancelsAt"/>).</item>
/// <item>Past its end, an active subscription that isn't set to cancel is waiting for Stripe's renewal, which may simply
/// be late (<see cref="PlanCalculator.IsEntitled"/>): serving waits for it, but that isn't a loss until Stripe says the
/// renewal failed or the subscription ended (<see cref="RenewalPending"/>).</item>
/// </list>
/// </summary>
public static class AyrportServingSchedule
{
    public const string Product = "ayrport";

    /// <summary>The end of the period the subscription covers, or null when it covers none (it may be in the past).</summary>
    public static DateTime? CoveredThrough(WorkspaceBilling billing, DateTime now)
    {
        if (billing.Status is SubscriptionStatus.PastDue or SubscriptionStatus.Unpaid && billing.RetainsPaidAccess(now))
            return billing.RetainedUntil;
        if (billing.StripeSubscriptionId is null || billing.PeriodRefunded() ||
            billing.Status is not (SubscriptionStatus.Active or SubscriptionStatus.Trialing) || billing.CancelledAt(now))
            return null;
        var covered = billing.AwaitingPeriodPayment ? billing.CurrentPeriodEnd : billing.PaidThrough;
        return billing.CancelsAt is { } cancelsAt && covered > cancelsAt ? cancelsAt : covered;
    }

    /// <summary>
    /// The next moment the workspace would stop serving <paramref name="product"/>'s content without news from Stripe,
    /// or null when it doesn't serve now: the covered period's end, or earlier when only retained items publish.
    /// </summary>
    public static DateTime? Deadline(WorkspaceBilling billing, ProductCatalog catalog, DateTime now, string product = Product)
    {
        if (CoveredThrough(billing, now) is not { } covered || covered <= now)
            return null;

        var current = Publishes(PlanCalculator.FromItems(billing.Items, catalog), catalog, product);
        var retained = billing.RetainedUntil is { } retainedUntil && retainedUntil > now &&
            billing.RetainedItems is { } retainedItems &&
            Publishes(PlanCalculator.FromItems(retainedItems, catalog), catalog, product);
        if (!current && !retained)
            return null;
        if (!current && retained && billing.RetainedUntil < covered)
            return billing.RetainedUntil;
        return covered;
    }

    /// <summary>
    /// An active subscription that isn't set to cancel and still sells publishing: past its deadline, its renewal is
    /// pending, not lost.
    /// </summary>
    public static bool RenewalPending(WorkspaceBilling billing, ProductCatalog catalog, string product = Product) =>
        billing.StripeSubscriptionId is not null && !billing.PeriodRefunded() &&
        billing.Status == SubscriptionStatus.Active && !billing.CancelAtPeriodEnd &&
        Publishes(PlanCalculator.FromItems(billing.Items, catalog), catalog, product);

    private static bool Publishes(WorkspacePlan? plan, ProductCatalog catalog, string product) =>
        plan?.ProductTiers.TryGetValue(product, out var tier) == true &&
        catalog.FindProduct(product)?.Tiers.TryGetValue(tier, out var definition) == true &&
        definition.Features.Contains(ServingEntitlementService.PublishFeature);
}
