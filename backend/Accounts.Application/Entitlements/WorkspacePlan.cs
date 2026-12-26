using Accounts.Application.Catalog;

namespace Accounts.Application.Entitlements;

/// <summary>
/// What a workspace's subscription entitles it to (from <c>WorkspaceBilling</c> via the plan source); no plan means
/// Free for every product with <c>FreeEnabled</c>.
/// </summary>
/// <param name="ProductTiers">Product key to tier for every product the subscription covers (All Apps covers all).</param>
/// <param name="Seats">Paid seats (the Team items' quantity); null when the tier has no seats.</param>
/// <param name="IncludedUsageMicros">
/// Included usage per period from the subscription's items (per seat × seats, or flat), or null to derive it from
/// the tier definitions.
/// </param>
/// <param name="SpendLimitMicros">The on-demand spend limit per period, or null when on-demand usage is off.</param>
/// <param name="PeriodUnpaid">
/// The current period's invoice failed and isn't paid: its included usage is capped at what was used until the payment
/// arrives (the ledger), and on-demand usage is off.
/// </param>
/// <param name="Suspended">
/// Past the grace period, or unpaid in Stripe: the workspace gets Free's products and limits, while the plan still
/// says what its paid period includes once the invoice is paid.
/// </param>
public sealed record WorkspacePlan(
    IReadOnlyDictionary<string, string> ProductTiers,
    int? Seats,
    long? IncludedUsageMicros = null,
    long? SpendLimitMicros = null,
    bool PeriodUnpaid = false,
    bool Suspended = false)
{
    /// <summary>A plan of one tier for <paramref name="products"/>.</summary>
    public WorkspacePlan(string tier, IEnumerable<string> products, int? seats, long? includedUsageMicros = null, long? spendLimitMicros = null)
        : this(products.ToDictionary(p => p, _ => tier.ToLowerInvariant(), StringComparer.Ordinal), seats, includedUsageMicros, spendLimitMicros)
    {
    }

    /// <summary>Additive caps from compatible add-ons, keyed by product.limit. Applied once per workspace.</summary>
    public IReadOnlyDictionary<string, int>? LimitIncreases { get; init; }

    /// <summary>The highest tier among the covered products (Free when none).</summary>
    public string Tier => ProductTiers.Values.OrderByDescending(Tiers.Rank).FirstOrDefault() ?? Tiers.Free;

    /// <summary>The higher of two plans in every dimension (used while a decrease waits for the period end).</summary>
    public static WorkspacePlan Max(WorkspacePlan a, WorkspacePlan b)
    {
        var tiers = new Dictionary<string, string>(a.ProductTiers, StringComparer.Ordinal);
        foreach (var (product, tier) in b.ProductTiers)
        {
            if (!tiers.TryGetValue(product, out var current) || Tiers.Rank(tier) > Tiers.Rank(current))
                tiers[product] = tier;
        }
        return new WorkspacePlan(
            tiers,
            a.Seats is null && b.Seats is null ? null : Math.Max(a.Seats ?? 0, b.Seats ?? 0),
            a.IncludedUsageMicros is null && b.IncludedUsageMicros is null
                ? null
                : Math.Max(a.IncludedUsageMicros ?? 0, b.IncludedUsageMicros ?? 0),
            a.SpendLimitMicros ?? b.SpendLimitMicros,
            a.PeriodUnpaid || b.PeriodUnpaid,
            a.Suspended && b.Suspended);
    }
}

/// <summary>Where subscriptions come from: the billing tables, or nothing (<see cref="FreePlanSource"/>) with billing off.</summary>
public interface IWorkspacePlanSource
{
    Task<IReadOnlyDictionary<string, WorkspacePlan>> GetPlansAsync(
        IReadOnlyCollection<string> workspaceIds, CancellationToken cancellationToken);
}

/// <summary>No subscriptions: every workspace is on Free for every product with <c>FreeEnabled</c> (billing off).</summary>
public sealed class FreePlanSource : IWorkspacePlanSource
{
    private static readonly IReadOnlyDictionary<string, WorkspacePlan> None = new Dictionary<string, WorkspacePlan>();

    public Task<IReadOnlyDictionary<string, WorkspacePlan>> GetPlansAsync(
        IReadOnlyCollection<string> workspaceIds, CancellationToken cancellationToken) => Task.FromResult(None);
}

public static class WorkspacePlanSourceExtensions
{
    public static async Task<WorkspacePlan?> GetPlanAsync(
        this IWorkspacePlanSource source, string workspaceId, CancellationToken cancellationToken)
    {
        var plans = await source.GetPlansAsync([workspaceId], cancellationToken);
        return plans.GetValueOrDefault(workspaceId);
    }
}
