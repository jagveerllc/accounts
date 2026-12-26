using Accounts.Application.Catalog;
using Accounts.Domain.Common;
using Accounts.Domain.Usage;
using Accounts.Domain.Workspaces;

namespace Accounts.Application.Entitlements;

/// <summary>A product a workspace may use, with its tier's features and limits (null limit = unlimited).</summary>
public sealed record ProductEntitlement(
    string Product, string Tier, IReadOnlyList<string> Features, IReadOnlyDictionary<string, int?> Limits)
{
    // Captured alongside the exact profile, never via a second query that could miss a concurrent revocation.
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime? GrantEnds { get; init; }
}

/// <summary>Everything a workspace is entitled to.</summary>
/// <param name="UsageTier">The highest tier of the subscription, or Free.</param>
/// <param name="Products">Products the workspace may use. A product missing here isn't included.</param>
/// <param name="Caps">Membership caps (members limit, and seats on the Team tier).</param>
/// <param name="IncludedUsageMicros">Included usage for a whole paid period (the ledger prorates increases).</param>
/// <param name="SpendLimitMicros">The on-demand spend limit per period, or null when on-demand usage is off.</param>
/// <param name="IncludedUnpaidMicros">Included usage that stays usable while the period is unpaid (Free's Personal allowance, or 0).</param>
/// <param name="PeriodUnpaid">The current period's invoice failed and isn't paid.</param>
/// <param name="PaidIncludedMicros">
/// What the paid period includes when it differs from <paramref name="IncludedUsageMicros"/> (a suspended plan shows
/// Free's amount but the ledger keeps the paid grant, capped, for when the invoice is paid).
/// </param>
public sealed record WorkspaceEntitlements(
    string UsageTier,
    IReadOnlyDictionary<string, ProductEntitlement> Products,
    MembershipCaps Caps,
    long IncludedUsageMicros,
    long? SpendLimitMicros,
    long IncludedUnpaidMicros = 0,
    bool PeriodUnpaid = false,
    long? PaidIncludedMicros = null)
{
    /// <summary>Nobody runs out of the included usage (<see cref="WithoutBilling"/>).</summary>
    public bool UsageUnlimited => IncludedUsageMicros >= Money.MaxChargeMicros;

    /// <summary>What the ledger grants per period.</summary>
    public IncludedUsage Included => new(PaidIncludedMicros ?? IncludedUsageMicros, IncludedUnpaidMicros, PeriodUnpaid);
}

/// <summary>
/// Turns the catalog and a workspace's plan into entitlements. Pure:
/// <list type="bullet">
/// <item>A product the plan covers gets the plan's tier for it; any other product gets Free when its
/// <c>FreeEnabled</c> is on, and is otherwise not included.</item>
/// <item>Members: a Personal workspace has one. A Team's cap is the smallest <c>members</c> limit among the products
/// its plan covers (all included products without a plan); null = no cap. Seats cap billable members on the Team and
/// Enterprise tiers.</item>
/// <item>Included usage: with a plan from billing, the sum over its items (per seat × seats, or flat) plus, for a
/// Personal workspace, the Free tier's Personal allowance (saas-design.md 12.15). Without one, Free: the Personal allowance
/// for a Personal workspace and nothing for a Team, so free teams can't multiply it (its members use their own,
/// <see cref="Usage.OwnUsage"/>).</item>
/// </list>
/// </summary>
public static class EntitlementCalculator
{
    public const string MembersLimit = "members";

    /// <summary>
    /// The platform's feature name for "this product's agent members": while a product's entitlements include it,
    /// that product may create agents in the Team or raise them to Member (the workspace service API).
    /// </summary>
    public const string AgentMembersFeature = "agent_members";

    public static WorkspaceEntitlements Compute(
        ProductCatalog catalog, WorkspaceKind kind, int billableMembers, WorkspacePlan? plan)
    {
        if (plan is { Suspended: true })
        {
            // Free's products and limits; the ledger keeps the paid period's grant, capped until the payment.
            var paid = Compute(catalog, kind, billableMembers, plan with { Suspended = false });
            return Compute(catalog, kind, billableMembers, null) with
            {
                PeriodUnpaid = plan.PeriodUnpaid,
                PaidIncludedMicros = paid.IncludedUsageMicros
            };
        }

        var products = ComputeProducts(catalog, plan);

        int? maxMembers;
        if (kind == WorkspaceKind.Personal)
        {
            maxMembers = 1;
        }
        else
        {
            // A paid plan sets the cap; a Free product alongside it doesn't shrink the team.
            var capping = plan is { ProductTiers.Count: > 0 }
                ? products.Values.Where(p => plan.ProductTiers.ContainsKey(p.Product))
                : products.Values;
            var limits = capping
                .Select(p => p.Limits.TryGetValue(MembersLimit, out var limit) ? limit : null)
                .OfType<int>()
                .ToList();
            maxMembers = limits.Count > 0 ? limits.Min() : null;
        }

        var usageTier = plan?.Tier ?? Tiers.Free;
        int? maxSeats = kind == WorkspaceKind.Team ? plan?.Seats : null;

        long included = 0;
        long personalAllowance = 0;
        if (products.Count > 0)
        {
            personalAllowance = kind == WorkspaceKind.Personal && catalog.TierDefinitions.TryGetValue(Tiers.Free, out var free)
                ? free.IncludedPersonalMicros
                : 0;
            if (plan?.IncludedUsageMicros is { } fromItems)
            {
                included = fromItems + personalAllowance;
            }
            else if (catalog.TierDefinitions.TryGetValue(usageTier, out var tier))
            {
                included = kind == WorkspaceKind.Personal
                    ? tier.IncludedPersonalMicros + (usageTier == Tiers.Free ? 0 : tier.IncludedPerSeatMicros)
                    : Math.Min(Money.MaxChargeMicros, tier.IncludedPerSeatMicros * (plan?.Seats ?? Math.Max(1, billableMembers)));
            }
        }

        return new WorkspaceEntitlements(
            usageTier,
            products,
            new MembershipCaps(maxMembers, maxSeats),
            included,
            plan?.SpendLimitMicros,
            personalAllowance,
            plan?.PeriodUnpaid ?? false);
    }

    public static IReadOnlyDictionary<string, ProductEntitlement> ComputeProducts(
        ProductCatalog catalog, WorkspacePlan? plan)
    {
        var result = new SortedDictionary<string, ProductEntitlement>(StringComparer.Ordinal);
        foreach (var product in catalog.Products.Values)
        {
            string? tierKey = null;
            if (plan is not null && plan.ProductTiers.TryGetValue(product.Key, out var planTier) &&
                product.Tiers.ContainsKey(planTier.ToLowerInvariant()))
                tierKey = planTier.ToLowerInvariant();
            else if (product.FreeEnabled && product.Tiers.ContainsKey(Tiers.Free))
                tierKey = Tiers.Free;

            if (tierKey is null)
                continue;
            var tier = product.Tiers[tierKey];
            var limits = tier.Limits;
            if (plan?.LimitIncreases is { Count: > 0 } extra)
            {
                limits = limits.ToDictionary(l => l.Key,
                    l => checked(l.Value + extra.GetValueOrDefault(product.Key + "." + l.Key)), StringComparer.Ordinal);
            }
            result[product.Key] = new ProductEntitlement(product.Key, tierKey, tier.Features, limits);
        }
        return result;
    }
}
