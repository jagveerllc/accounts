using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;

namespace Accounts.Application.Billing;

/// <summary>The same coverage rules apply to checkout, changes, Stripe synchronization and entitlement reads.</summary>
internal static class OfferSelection
{
    public static bool ContainsCustom(IEnumerable<PlanItem> lines, ProductCatalog catalog) =>
        lines.Any(i => catalog.Billing.FindItem(i.Item) is { Custom: true });

    private static DomainException Invalid(string reason) => DomainException.Invalid("invalid-plan", reason);

    public static void CheckRevision(ProductCatalog catalog, string? revision)
    {
        if (revision != catalog.Revision)
            throw DomainException.Conflict("stale-catalog", "Offers have changed. Reload pricing and choose again.");
    }

    public static IReadOnlyList<PlanItem> Select(
        IReadOnlyList<string> keys, ProductCatalog catalog, WorkspaceKind kind, int seats, string? revision,
        IReadOnlyList<PlanItem>? existing = null)
    {
        if (keys.Count is < 1 or > 20 || keys.Distinct(StringComparer.Ordinal).Count() != keys.Count)
            throw Invalid("Choose from one to twenty distinct offers.");
        var lines = new List<PlanItem>();
        foreach (var key in keys.Order(StringComparer.Ordinal))
        {
            var item = catalog.Billing.FindItem(key) ?? throw Invalid("Unknown offer.");
            if (item.Retired && existing?.Any(line => line.Item == key && (!item.PerSeat || seats <= line.Quantity)) != true)
                throw Invalid("This offer has been retired. Choose an available price.");
            if (item.WorkspaceKind != (kind == WorkspaceKind.Personal ? "personal" : "team"))
                throw Invalid($"Choose a {item.WorkspaceKind} workspace for this offer.");
            lines.Add(new PlanItem(key, item.PerSeat ? seats : 1));
        }
        if (revision != null || ContainsCustom(lines, catalog) || existing != null && ContainsCustom(existing, catalog))
            CheckRevision(catalog, revision);
        Resolve(lines, catalog);
        return lines;
    }

    public static WorkspacePlan Resolve(IReadOnlyList<PlanItem> lines, ProductCatalog catalog)
    {
        var profiles = new Dictionary<string, string>(StringComparer.Ordinal);
        var increases = new Dictionary<string, int>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        BillingInterval? interval = null;
        string? kind = null;
        int? seats = null;
        long included = 0;
        foreach (var line in lines)
        {
            var item = catalog.Billing.FindItem(line.Item) ?? throw Invalid("A subscription item is unknown.");
            if (!seen.Add(item.Key))
                throw Invalid("Select each price only once.");
            interval ??= item.Interval;
            kind ??= item.WorkspaceKind;
            if (interval != item.Interval || kind != item.WorkspaceKind)
                throw Invalid("All offers must use one billing interval and workspace kind.");
            if (item.PerSeat)
                seats ??= line.Quantity;
            if (line.Quantity < 1 || line.Quantity != (item.PerSeat ? seats : 1))
                throw Invalid("Use one shared seat count and quantity one for flat prices.");
            foreach (var (product, profile) in catalog.ProfilesOf(item))
                if (!profiles.TryAdd(product, profile))
                    throw Invalid($"Choose only one base offer covering {product}.");
            if (item.AddOn && !lines.Any(other => item.CompatibleWith.Contains(other.Item)))
                throw Invalid("An add-on requires a compatible base offer in the same subscription.");
            foreach (var (target, amount) in item.LimitIncreases)
            {
                if (increases.GetValueOrDefault(target) > int.MaxValue - amount)
                    throw Invalid("The combined add-ons exceed the supported limit.");
                increases[target] = increases.GetValueOrDefault(target) + amount;
            }
            included = Math.Min(Money.MaxChargeMicros, checked(included + item.IncludedUsageMicros * line.Quantity));
        }
        foreach (var (target, amount) in increases)
        {
            var parts = target.Split('.', 2);
            var cap = catalog.Products[parts[0]].Tiers[profiles[parts[0]]].Limits[parts[1]];
            var rule = catalog.Products[parts[0]].LimitRules.GetValueOrDefault(parts[1]);
            if (cap is null || cap > (rule?.Maximum ?? int.MaxValue) - amount ||
                rule?.Stackable == false && lines.Count(line => catalog.Billing.FindItem(line.Item)!.LimitIncreases.ContainsKey(target)) > 1)
                throw Invalid("The combined add-ons exceed the supported limit.");
        }
        return new WorkspacePlan(profiles, seats, included) { LimitIncreases = increases };
    }

    public static void CheckCapacity(Workspace workspace, IReadOnlyList<PlanItem> lines, ProductCatalog catalog)
    {
        if (workspace.Kind != WorkspaceKind.Team || !ContainsCustom(lines, catalog))
            return;
        var plan = Resolve(lines, catalog);
        var caps = EntitlementCalculator.Compute(catalog, workspace.Kind, workspace.BillableMemberCount, plan).Caps;
        if (caps.MaxMembers is { } max && (workspace.MemberCount > max || plan.Seats > max))
            throw DomainException.Conflict("members-over-limit",
                $"This plan supports {max} team members, including viewers and agents. Choose a larger plan or reduce the team first.");
    }

    /// <summary>Pure expansions are immediate. Reductions and incomparable replacements wait for renewal.
    /// Never compare labels, lexical order, currency amounts or arbitrary profile ranks.</summary>
    public static PlanChanges.Split Transition(
        IReadOnlyList<PlanItem> before, IReadOnlyList<PlanItem> after, ProductCatalog catalog)
    {
        if (PlanChanges.Same(before, after))
            return new(null, null);
        var old = Resolve(before, catalog);
        var next = Resolve(after, catalog);
        var oldInterval = catalog.Billing.FindItem(before[0].Item)!.Interval;
        var nextInterval = catalog.Billing.FindItem(after[0].Item)!.Interval;
        var oldProducts = EntitlementCalculator.ComputeProducts(catalog, old);
        var nextProducts = EntitlementCalculator.ComputeProducts(catalog, next);
        var expands = next.ProductTiers.Keys.Intersect(old.ProductTiers.Keys).Any() &&
            old.ProductTiers.Keys.All(p => next.ProductTiers.ContainsKey(p) &&
                Includes(nextProducts[p], oldProducts[p], catalog.Products[p])) &&
            (next.Seats ?? int.MaxValue) >= (old.Seats ?? 1) &&
            (oldInterval != nextInterval || next.IncludedUsageMicros >= old.IncludedUsageMicros) &&
            !(oldInterval == BillingInterval.Yearly && nextInterval == BillingInterval.Monthly);
        return expands ? new(after, null) : new(null, after);
    }

    private static bool Includes(ProductEntitlement candidate, ProductEntitlement previous, CatalogProduct product)
    {
        if (!previous.Features.All(candidate.Features.Contains))
            return false;
        // Unlike a quota, a shorter interval gives more.
        if (product.LimitRules.Any(pair => pair.Value.LowerIsBetter &&
                (candidate.Limits.GetValueOrDefault(pair.Key) ?? 0) > (previous.Limits.GetValueOrDefault(pair.Key) ?? 0)))
            return false;
        if (candidate.Limits.GetValueOrDefault("members") is int && previous.Limits.GetValueOrDefault("members") is null)
            return false;
        return previous.Limits.All(limit =>
            product.LimitRules.GetValueOrDefault(limit.Key)?.LowerIsBetter == true ||
            candidate.Limits.TryGetValue(limit.Key, out var value) &&
            (value == null || limit.Value != null && value >= limit.Value));
    }
}
