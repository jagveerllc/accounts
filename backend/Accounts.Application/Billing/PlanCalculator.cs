using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;

namespace Accounts.Application.Billing;

/// <summary>Turns a workspace's billing row into the plan entitlements come from.</summary>
public static class PlanCalculator
{
    /// <summary>
    /// The subscription grants its plan: active or trialing, or past due within the grace period. Unpaid, canceled,
    /// incomplete and paused subscriptions don't, and neither does one set to cancel at its period end once that
    /// moment has come (<see cref="WorkspaceBilling.CancelsAt"/>), whatever Stripe's status says until its deletion
    /// event arrives. An active subscription that doesn't cancel stays entitled past its period end: Stripe's renewal
    /// may simply be late.
    /// </summary>
    public static bool IsEntitled(WorkspaceBilling billing, DateTime now, TimeSpan gracePeriod) =>
        billing.StripeSubscriptionId is not null && !billing.PeriodRefunded() && !billing.CancelledAt(now) && billing.Status switch
        {
            SubscriptionStatus.Active or SubscriptionStatus.Trialing => true,
            SubscriptionStatus.PastDue => billing.GraceEndsAt(gracePeriod) > now || billing.RetainsPaidAccess(now),
            SubscriptionStatus.Unpaid => billing.RetainsPaidAccess(now),
            _ => false
        };

    /// <summary>
    /// The plan, or null for Free.
    /// <list type="bullet">
    /// <item>While a decrease applied just before renewal waits for the period end, the higher of the old and new items
    /// applies to products, features, limits and included usage (saas-design.md 12.5) - but seats are always Stripe's current
    /// quantity, so nobody joins beyond what the next period is paid for.</item>
    /// <item>Past due within the grace period: features and limits stay; on-demand usage is off; when the current
    /// period's own invoice is unpaid, its included usage is capped at what was used (<see cref="WorkspacePlan.PeriodUnpaid"/>).</item>
    /// <item>Past the grace period, or unpaid in Stripe: a suspended plan (Free's products and limits) that still tells
    /// the ledger what the period includes once paid.</item>
    /// <item>Ended (cancelled, for example for non-payment) in a period it never paid for: Free, with that period's
    /// grant still capped until its end, so ending the subscription never gives back what wasn't paid. The ledger
    /// normally starts a Free period when it ended anyway.</item>
    /// <item>Set to cancel at its period end, from that moment: Free, even before Stripe says it ended and even when
    /// it is past due (nothing after the end is ever paid for, so no suspended plan keeps a grant for it).</item>
    /// </list>
    /// </summary>
    public static WorkspacePlan? Compute(WorkspaceBilling? billing, ProductCatalog catalog, DateTime now, TimeSpan gracePeriod)
    {
        if (billing?.StripeSubscriptionId is null)
            return null;
        // The provider still reports the subscription active after a refund. Keep Free and cap
        // the paid included-usage grant without deducting purchased credit or touching renewal.
        if (billing.PeriodRefunded())
            return billing.CurrentPeriodEnd > now ? EndedUnpaid : null;
        var entitled = IsEntitled(billing, now, gracePeriod);
        var failed = billing.Status is SubscriptionStatus.PastDue or SubscriptionStatus.Unpaid && !billing.CancelledAt(now);
        if (!entitled && !failed)
            return billing.EndedUnpaidAt(now) ? EndedUnpaid : null;

        var current = FromItems(billing.Items, catalog);
        var plan = current;
        if (billing.RetainedItems is { } retained && billing.RetainedUntil > now && FromItems(retained, catalog) is { } kept)
        {
            // A versioned replacement takes effect at renewal. Keep exactly the old coverage until then,
            // including add-ons. Mixing profiles here could grant features from both offers at once.
            if (current is null || OfferSelection.ContainsCustom(retained, catalog) || OfferSelection.ContainsCustom(billing.Items, catalog))
                plan = kept with { Seats = current?.Seats ?? kept.Seats };
            else
                plan = WorkspacePlan.Max(current, kept) with { Seats = current.Seats ?? kept.Seats };
        }
        if (plan is null)
            return null;
        return plan with
        {
            SpendLimitMicros = billing.OnDemandEnabled && entitled && !failed ? billing.SpendLimitMicros : null,
            PeriodUnpaid = billing.CurrentPeriodUnpaid && !billing.RetainsPaidAccess(now),
            Suspended = !entitled
        };
    }

    /// <summary>Free (no products of its own) while the ended subscription's unpaid period lasts.</summary>
    private static readonly WorkspacePlan EndedUnpaid =
        new(new Dictionary<string, string>(StringComparer.Ordinal), null, PeriodUnpaid: true);

    /// <summary>
    /// The plan of a set of items: each item's tier for the products it covers, seats from the Team items, and included
    /// usage summed over items (per seat × seats, or flat). Null when no item is in the catalog.
    /// </summary>
    public static WorkspacePlan? FromItems(IEnumerable<PlanItem> items, ProductCatalog catalog)
    {
        var lines = items.ToList();
        if (OfferSelection.ContainsCustom(lines, catalog))
            return OfferSelection.Resolve(lines, catalog);
        var tiers = new Dictionary<string, string>(StringComparer.Ordinal);
        int? seats = null;
        long included = 0;
        var any = false;
        foreach (var item in lines)
        {
            if (catalog.Billing.FindItem(item.Item) is not { } definition)
                continue;
            any = true;
            foreach (var product in catalog.ProductsOf(definition))
            {
                if (!tiers.TryGetValue(product, out var tier) || Tiers.Rank(definition.Tier) > Tiers.Rank(tier))
                    tiers[product] = definition.Tier;
            }
            var quantity = definition.PerSeat ? Math.Max(1, item.Quantity) : 1;
            if (definition.PerSeat)
                seats = Math.Max(seats ?? 0, quantity);
            included += definition.IncludedUsageMicros * quantity;
        }
        return any ? new WorkspacePlan(tiers, seats, Math.Min(included, Money.MaxChargeMicros)) : null;
    }
}

/// <summary>
/// A plan as the account center describes it: All Apps or a set of products, an interval and seats (1 on Pro). The
/// tier follows the workspace: Pro for Personal workspaces, Team for teams.
/// </summary>
public sealed record PlanShape(bool AllApps, IReadOnlyList<string> Products, BillingInterval Interval, int Seats)
{
    public static string TierFor(WorkspaceKind kind) => kind == WorkspaceKind.Personal ? Tiers.Pro : Tiers.Team;

    /// <summary>The shape of a set of items, or null when none is in the catalog.</summary>
    public static PlanShape? Of(IEnumerable<PlanItem> items, ProductCatalog catalog)
    {
        var known = items
            .Select(i => (Item: i, Definition: catalog.Billing.FindItem(i.Item)))
            .Where(x => x.Definition is not null)
            .ToList();
        if (known.Count == 0)
            return null;
        var allApps = known.Any(x => x.Definition!.IsAllApps);
        var products = known.Where(x => !x.Definition!.IsAllApps)
            .SelectMany(x => catalog.ProductsOf(x.Definition!)).Distinct().Order(StringComparer.Ordinal).ToList();
        var interval = known.Any(x => x.Definition!.Interval == BillingInterval.Yearly) ? BillingInterval.Yearly : BillingInterval.Monthly;
        var seats = known.Max(x => x.Definition!.PerSeat ? x.Item.Quantity : 1);
        return new PlanShape(allApps, products, interval, seats);
    }

    /// <summary>The catalog items for this shape on <paramref name="tier"/>; throws when the catalog doesn't sell it.</summary>
    public IReadOnlyList<PlanItem> ToItems(string tier, ProductCatalog catalog)
    {
        var products = Products.Distinct().Order(StringComparer.Ordinal).ToList();
        if (AllApps) products.Insert(0, BillingCatalog.AllApps);
        if (products.Count == 0)
            throw DomainException.Invalid("invalid-plan", "Choose at least one product, or All Apps.");
        return products.Select(product =>
        {
            var item = catalog.Billing.FindItem(product, tier, Interval)
                ?? throw DomainException.Invalid("invalid-plan",
                    $"{catalog.ProductName(product)} isn't sold on the {tier} tier {BillingCatalog.IntervalKey(Interval)}.");
            return new PlanItem(item.Key, item.PerSeat ? Seats : 1);
        }).ToList();
    }

    /// <summary>The products the shape covers.</summary>
    public IReadOnlyList<string> CoveredProducts(ProductCatalog catalog) => AllApps
        ? catalog.Products.Keys.ToList()
        : Products;
}

/// <summary>
/// Splits a requested plan into what happens now and what waits for renewal (saas-design.md 12.5): increases (a product,
/// All Apps, Monthly to Yearly, more seats) are prorated and invoiced at once; decreases (removing a product,
/// leaving All Apps, Yearly to Monthly, fewer seats) are stored and applied at the period boundary. A request that
/// is both is refused, so every change is predictable.
/// </summary>
public static class PlanChanges
{
    public sealed record Split(IReadOnlyList<PlanItem>? Immediate, IReadOnlyList<PlanItem>? Pending);

    public static Split Decompose(PlanShape current, PlanShape target, string tier, ProductCatalog catalog)
    {
        var interval = current.Interval == BillingInterval.Yearly || target.Interval == BillingInterval.Yearly
            ? BillingInterval.Yearly
            : BillingInterval.Monthly;
        var allApps = current.AllApps || target.AllApps;
        var products = allApps ? [] : current.Products.Union(target.Products).ToList();
        var upgraded = new PlanShape(allApps, products, interval, Math.Max(current.Seats, target.Seats));

        var currentItems = current.ToItems(tier, catalog);
        var immediateItems = upgraded.ToItems(tier, catalog);
        var targetItems = target.ToItems(tier, catalog);
        return new Split(
            Same(immediateItems, currentItems) ? null : immediateItems,
            Same(targetItems, immediateItems) ? null : targetItems);
    }

    public static bool Same(IEnumerable<PlanItem> a, IEnumerable<PlanItem> b) =>
        a.OrderBy(i => i.Item, StringComparer.Ordinal).SequenceEqual(b.OrderBy(i => i.Item, StringComparer.Ordinal));

    /// <summary>A licensed item of the subscription as Stripe has it.</summary>
    public sealed record CurrentItem(string ItemId, BillingItem Definition, long Quantity);

    /// <summary>
    /// The Stripe item changes that turn <paramref name="current"/> into <paramref name="target"/>: an item of the same
    /// product keeps its subscription item (new price and/or quantity), others are added or deleted. The metered
    /// on-demand item follows the interval.
    /// </summary>
    public static IReadOnlyList<SubscriptionItemChange> Diff(
        IReadOnlyList<CurrentItem> current, IReadOnlyList<PlanItem> target, ProductCatalog catalog, PriceBook prices,
        (string ItemId, string PriceId)? onDemandItem)
    {
        var changes = new List<SubscriptionItemChange>();
        var unmatched = current.ToList();
        BillingInterval? targetInterval = null;
        foreach (var item in target)
        {
            var definition = catalog.Billing.FindItem(item.Item)
                ?? throw new InvalidOperationException($"{item.Item} isn't in the catalog.");
            targetInterval = definition.Interval;
            // A retired item can remain on an existing subscription and change its seat quantity
            // without a new Stripe price. Match exact keys first to preserve grandfathered item IDs.
            var same = unmatched.FirstOrDefault(c => c.Definition.Key == definition.Key);
            if (same != null)
            {
                unmatched.Remove(same);
                if (same.Quantity != item.Quantity)
                    changes.Add(new SubscriptionItemChange(same.ItemId, null, item.Quantity));
                continue;
            }
            var price = prices.Find(definition.Key) ?? throw PriceUnavailable(definition.Key);
            var match = unmatched.FirstOrDefault(c => c.Definition.Product == definition.Product &&
                !target.Any(t => t.Item == c.Definition.Key));
            if (match is null)
            {
                changes.Add(new SubscriptionItemChange(null, price.Id, item.Quantity));
                continue;
            }
            unmatched.Remove(match);
            changes.Add(new SubscriptionItemChange(match.ItemId, price.Id, item.Quantity));
        }
        changes.AddRange(unmatched.Select(u => new SubscriptionItemChange(u.ItemId, null, null, Delete: true)));

        if (onDemandItem is { } metered && targetInterval is { } interval && catalog.Billing.OnDemand is { } onDemand &&
            onDemand.PriceKeys.TryGetValue(interval, out var key))
        {
            var price = prices.Find(key) ?? throw PriceUnavailable(key);
            if (price.Id != metered.PriceId)
                changes.Add(new SubscriptionItemChange(metered.ItemId, price.Id, null));
        }
        return changes;
    }

    public static DomainException PriceUnavailable(string key) =>
        DomainException.Conflict("price-unavailable", $"The price {key} isn't available right now. Try again later.");
}
