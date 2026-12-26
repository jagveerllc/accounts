using System.Text.RegularExpressions;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;

namespace Accounts.Application.Catalog;

/// <summary>A subscription item of the catalog: a product (or All Apps) × tier × interval, named by its lookup key.</summary>
/// <param name="Key">The Stripe price lookup key, e.g. <c>chaox_team_monthly</c>.</param>
/// <param name="Product">A product key, or <see cref="BillingCatalog.AllApps"/>.</param>
/// <param name="IncludedUsageMicros">Included usage per seat (Team) or flat (Pro) per billing period.</param>
/// <param name="UnitAmountMicros">The catalog's price (bootstrap only; the runtime shows Stripe's).</param>
public sealed record BillingItem(
    string Key, string Product, string Tier, BillingInterval Interval, long IncludedUsageMicros, long UnitAmountMicros)
{
    public bool IsAllApps => Product == BillingCatalog.AllApps;

    /// <summary>Team items are per seat (quantity = seats); Pro items are flat (quantity 1).</summary>
    public bool PerSeat => SeatPricing ?? Tier == Tiers.Team;
    public string WorkspaceKind => Eligibility ?? (Tier == Tiers.Team ? "team" : "personal");
    public bool Custom => Eligibility != null;
    public bool AddOn => CompatibleWith.Count != 0;

    public string? Name { get; init; }
    public string? Eligibility { get; init; }
    public bool? SeatPricing { get; init; }
    public int Version { get; init; } = 1;
    public bool Retired { get; init; }
    public bool SalesClosed { get; init; }
    public IReadOnlyDictionary<string, string> Profiles { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> CompatibleWith { get; init; } = [];
    public IReadOnlyDictionary<string, int> LimitIncreases { get; init; } = new Dictionary<string, int>();
}

public sealed record CreditPack(string Key, long CreditMicros, long PriceMicros);

public sealed record OnDemandSettings(string MeterEventName, IReadOnlyDictionary<BillingInterval, string> PriceKeys);

/// <summary>The validated billing part of the catalog.</summary>
public sealed class BillingCatalog
{
    /// <summary>The bundle's product key in the catalog and in <c>/checkout?product=</c>.</summary>
    public const string AllApps = "all-apps";

    public static readonly BillingCatalog Empty = new("usd", null, [], [], null);

    public BillingCatalog(
        string currency, string? contactUrl, IReadOnlyList<BillingItem> items, IReadOnlyList<CreditPack> creditPacks,
        OnDemandSettings? onDemand)
    {
        Currency = currency;
        ContactUrl = contactUrl;
        Items = items.ToDictionary(i => i.Key, StringComparer.Ordinal);
        CreditPacks = creditPacks.ToDictionary(p => p.Key, StringComparer.Ordinal);
        OnDemand = onDemand;
    }

    public string Currency { get; }

    public string? ContactUrl { get; }

    public IReadOnlyDictionary<string, BillingItem> Items { get; }

    public IReadOnlyDictionary<string, CreditPack> CreditPacks { get; }

    public OnDemandSettings? OnDemand { get; }

    public bool IsEmpty => Items.Count == 0;

    public BillingItem? FindItem(string? key) => key is not null && Items.TryGetValue(key, out var item) ? item : null;

    /// <summary>Whether any of <paramref name="items"/> is closed to sales, renewals included.</summary>
    public bool AnyClosed(IEnumerable<PlanItem> items) => items.Any(IsClosed);

    public bool IsClosed(PlanItem item) => FindItem(item.Item)?.SalesClosed == true;

    public BillingItem? FindItem(string product, string tier, BillingInterval interval) =>
        Items.Values.FirstOrDefault(i => !i.Custom && !i.Retired &&
            i.Product == product && i.Tier == tier && i.Interval == interval);

    /// <summary>Every lookup key the runtime must resolve: items, credit packs and on-demand prices.</summary>
    public IReadOnlyList<string> LookupKeys =>
        Items.Values.Where(i => !i.Retired).Select(i => i.Key)
            .Concat(CreditPacks.Keys)
            .Concat(OnDemand?.PriceKeys.Values ?? [])
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    public static BillingInterval? ParseInterval(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "monthly" or "month" => BillingInterval.Monthly,
        "yearly" or "year" or "annual" => BillingInterval.Yearly,
        _ => null
    };

    public static string IntervalKey(BillingInterval interval) => interval == BillingInterval.Yearly ? "yearly" : "monthly";

    internal static BillingCatalog From(CatalogOptions options)
    {
        var billing = options.Billing;
        if (billing is null)
            return Empty;

        bool Closed(CatalogBillingItemOptions item)
        {
            IEnumerable<string> keys = item.IsOffer
                ? item.Profiles.Keys.Concat(item.LimitIncreases.Keys.Select(k => k.Split('.')[0]))
                : item.Product.Trim().ToLowerInvariant() == AllApps ? options.Products.Keys : [item.Product.Trim()];
            return keys.Any(key => options.Products[key].CommerceState != "active");
        }

        var items = billing.Items.Select(i => new BillingItem(
                i.Key.ToLowerInvariant(),
                i.Value.Product.Trim().ToLowerInvariant(),
                i.Value.Tier.Trim().ToLowerInvariant(),
                ParseInterval(i.Value.Interval)!.Value,
                Money.ToMicros(i.Value.IncludedUsageUsd),
                Money.ToMicros(i.Value.UnitAmountUsd))
            {
                Name = i.Value.Name?.Trim(),
                Eligibility = i.Value.WorkspaceKind,
                SeatPricing = i.Value.PerSeat,
                Version = i.Value.Version,
                SalesClosed = Closed(i.Value),
                Retired = i.Value.Retired || Closed(i.Value),
                Profiles = new SortedDictionary<string, string>(i.Value.Profiles, StringComparer.Ordinal),
                CompatibleWith = i.Value.CompatibleWith?.Order(StringComparer.Ordinal).ToArray() ?? [],
                LimitIncreases = new SortedDictionary<string, int>(i.Value.LimitIncreases, StringComparer.Ordinal)
            })
            .OrderBy(i => i.Key, StringComparer.Ordinal)
            .ToList();
        var packs = billing.CreditPacks.Select(p => new CreditPack(
                p.Key.ToLowerInvariant(), Money.ToMicros(p.Value.CreditUsd), Money.ToMicros(p.Value.PriceUsd ?? p.Value.CreditUsd)))
            .OrderBy(p => p.CreditMicros)
            .ToList();
        OnDemandSettings? onDemand = null;
        if (billing.OnDemand is { } od)
        {
            var prices = od.Prices.Count == 0
                ? new Dictionary<BillingInterval, string>
                {
                    [BillingInterval.Monthly] = "on_demand_usage",
                    [BillingInterval.Yearly] = "on_demand_usage_yearly"
                }
                : od.Prices.ToDictionary(p => ParseInterval(p.Key)!.Value, p => p.Value.Trim().ToLowerInvariant());
            onDemand = new OnDemandSettings(od.MeterEventName.Trim(), prices);
        }
        return new BillingCatalog(billing.Currency.Trim().ToLowerInvariant(), billing.ContactUrl, items, packs, onDemand);
    }

    private static readonly Regex LookupKeyPattern = new("^[a-z0-9][a-z0-9_.-]{0,199}$", RegexOptions.CultureInvariant);
    private static readonly Regex EventNamePattern = new("^[a-z0-9_]{1,100}$", RegexOptions.CultureInvariant);

    internal static IEnumerable<string> Errors(CatalogOptions options)
    {
        var billing = options.Billing;
        if (billing is null)
            yield break;

        if (!Regex.IsMatch(billing.Currency ?? "", "^[a-z]{3}$"))
            yield return "Catalog:Billing:Currency must be a lowercase ISO currency code such as usd.";
        if (billing.ContactUrl is { Length: > 0 } contact && !Uri.TryCreate(contact, UriKind.Absolute, out _))
            yield return "Catalog:Billing:ContactUrl must be an absolute URL.";

        foreach (var error in OfferValidation.Errors(options, billing))
            yield return error;

        var combinations = new HashSet<(string, string, BillingInterval)>();
        foreach (var (key, item) in billing.Items)
        {
            var where = $"Catalog:Billing:Items:{key}";
            if (!LookupKeyPattern.IsMatch(key.ToLowerInvariant()))
                yield return $"{where}: lookup keys are lowercase letters, digits, '_', '-' and '.'.";
            var product = item.Product?.Trim().ToLowerInvariant() ?? "";
            var tier = item.Tier?.Trim().ToLowerInvariant() ?? "";
            var interval = ParseInterval(item.Interval);
            if (!item.IsOffer && product != AllApps && !options.Products.ContainsKey(product))
                yield return $"{where}: Product must be a catalog product or {AllApps} (got '{item.Product}').";
            if (!item.IsOffer && tier is not (Tiers.Pro or Tiers.Team))
                yield return $"{where}: Tier must be pro or team (Enterprise is contact-only).";
            if (interval is null)
                yield return $"{where}: Interval must be monthly or yearly.";
            if (item.UnitAmountUsd is < 0 or > 1_000_000)
                yield return $"{where}: UnitAmountUsd must be 0 to 1,000,000.";
            if (item.IncludedUsageUsd is < 0 or > 1_000_000)
                yield return $"{where}: IncludedUsageUsd must be 0 to 1,000,000.";
            if (item.IsOffer || item.Retired)
                continue;
            if (tier is Tiers.Pro or Tiers.Team)
            {
                IEnumerable<string> products = product == AllApps ? options.Products.Keys : [product];
                foreach (var covered in products.Where(p => options.Products.TryGetValue(p, out var definition) && !definition.Tiers.ContainsKey(tier)))
                    yield return $"{where}: product {covered} has no {tier} tier.";
            }
            if (interval is { } i && !combinations.Add((product, tier, i)))
                yield return $"{where}: another item already sells {product} {tier} {item.Interval}.";
        }

        foreach (var (key, pack) in billing.CreditPacks)
        {
            var where = $"Catalog:Billing:CreditPacks:{key}";
            if (!LookupKeyPattern.IsMatch(key.ToLowerInvariant()))
                yield return $"{where}: lookup keys are lowercase letters, digits, '_', '-' and '.'.";
            if (pack.CreditUsd is <= 0 or > 10_000)
                yield return $"{where}: CreditUsd must be more than 0 and at most 10,000.";
            if (pack.PriceUsd is < 0.5m or > 10_000)
                yield return $"{where}: PriceUsd must be 0.50 to 10,000.";
        }

        if (billing.OnDemand is { } onDemand)
        {
            if (!EventNamePattern.IsMatch(onDemand.MeterEventName ?? ""))
                yield return "Catalog:Billing:OnDemand:MeterEventName must be lowercase letters, digits and '_'.";
            foreach (var (interval, key) in onDemand.Prices)
            {
                if (ParseInterval(interval) is null)
                    yield return $"Catalog:Billing:OnDemand:Prices:{interval} must be monthly or yearly.";
                if (!LookupKeyPattern.IsMatch(key ?? ""))
                    yield return $"Catalog:Billing:OnDemand:Prices:{interval} must be a lookup key.";
            }
            var intervals = billing.Items.Values.Select(i => ParseInterval(i.Interval)).OfType<BillingInterval>().Distinct();
            var priced = onDemand.Prices.Keys.Select(ParseInterval).OfType<BillingInterval>().ToHashSet();
            foreach (var missing in intervals.Where(i => onDemand.Prices.Count > 0 && !priced.Contains(i)))
                yield return $"Catalog:Billing:OnDemand:Prices needs a {IntervalKey(missing)} price: items are sold {IntervalKey(missing)}.";
        }
    }
}
