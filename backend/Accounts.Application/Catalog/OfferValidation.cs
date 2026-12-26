using System.Text.Json;
using Accounts.Domain.Billing;

namespace Accounts.Application.Catalog;

/// <summary>Checks references before any prices are created or an offer is advertised.</summary>
internal static class OfferValidation
{
    internal const string SourceInterval = "source_interval_hours";

    /// <summary>
    /// Limits on the shortest time between checks: a lower number gives a workspace more, the opposite of every other
    /// limit. No value means no minimum.
    /// </summary>
    internal static readonly IReadOnlySet<string> Intervals =
        new HashSet<string>(StringComparer.Ordinal) { SourceInterval, "min_check_interval" };

    // One snapshot of each supported product's deploy/product.json limits, also used by installation.mjs.
    // The application must validate an operator's catalog even when the product source is not installed.
    private static readonly Lazy<Dictionary<string, string[]>> ProductLimits = new(() =>
    {
        using var source = typeof(OfferValidation).Assembly.GetManifestResourceStream("Accounts.ProductLimits.json")
            ?? throw new InvalidDataException("Product limit definitions are missing.");
        return JsonSerializer.Deserialize<Dictionary<string, string[]>>(source)
            ?? throw new InvalidDataException("Invalid product limit definitions.");
    });

    internal static bool KnownProduct(string product) => ProductLimits.Value.ContainsKey(product);

    // Operator extensions can add required keys but cannot make a product's own quotas optional.
    internal static IEnumerable<string> RequiredLimits(string product, CatalogProductOptions definition) =>
        ProductLimits.Value.GetValueOrDefault(product, []).Union(definition.RequiredLimits ?? [], StringComparer.Ordinal);

    public static IEnumerable<string> Errors(CatalogOptions options, CatalogBillingOptions billing)
    {
        var saleKeys = new HashSet<(string, string, string, BillingInterval?)>();
        var reserved = billing.CreditPacks.Keys.Concat(billing.OnDemand?.Prices.Values.AsEnumerable() ?? [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, item) in billing.Items)
        {
            var where = $"Catalog:Billing:Items:{key}";
            if (reserved.Contains(key))
                yield return $"{where}: subscription and usage prices must have distinct lookup keys.";
            if (!item.IsOffer)
                continue;

            if (!CatalogOptionsValidator.ValidId(item.Product) || item.Product is "all-apps" or "credit" or "on-demand" ||
                !CatalogOptionsValidator.ValidId(item.Tier) || item.Version < 1 || key != key.ToLowerInvariant())
                yield return $"{where}: use stable lowercase offer, tier and lookup keys and a positive version.";
            if (string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 100 || item.Name.Any(char.IsControl))
                yield return $"{where}: a short offer name is required.";
            if (item.WorkspaceKind is not ("personal" or "team") || item.PerSeat is null ||
                (item.WorkspaceKind == "personal" && item.PerSeat == true))
                yield return $"{where}: specify personal (flat only) or team and an explicit PerSeat flag.";
            if (item.UnitAmountUsd <= 0 || decimal.Round(item.UnitAmountUsd, 2) != item.UnitAmountUsd)
                yield return $"{where}: the subscription price must be a positive number of whole cents.";
            if (!item.Retired && !saleKeys.Add((item.Product, item.Tier, item.WorkspaceKind ?? "", BillingCatalog.ParseInterval(item.Interval))))
                yield return $"{where}: retire the previous offer price before activating a replacement.";

            if (item.Profiles.Count > 0)
            {
                if (item.CompatibleWith is { Count: > 0 } || item.LimitIncreases.Count != 0)
                    yield return $"{where}: an offer must be either base coverage or an add-on.";
                foreach (var (product, profile) in item.Profiles)
                    if (!CatalogOptionsValidator.ValidId(product) || !CatalogOptionsValidator.ValidId(profile) ||
                        !options.Products.TryGetValue(product, out var definition) || !definition.Tiers.ContainsKey(profile))
                        yield return $"{where}: unknown product profile {product}.{profile}.";
                continue;
            }

            if (item.CompatibleWith is not { Count: > 0 } bases || item.LimitIncreases.Count == 0)
            {
                yield return $"{where}: supply product profiles or a compatible base and explicit limit increases.";
                continue;
            }
            foreach (var baseKey in bases)
            {
                if (!billing.Items.TryGetValue(baseKey, out var parent) || parent.Profiles.Count == 0 ||
                    parent.WorkspaceKind != item.WorkspaceKind || BillingCatalog.ParseInterval(parent.Interval) != BillingCatalog.ParseInterval(item.Interval))
                {
                    yield return $"{where}: incompatible base offer {baseKey}.";
                    continue;
                }
                foreach (var (target, amount) in item.LimitIncreases)
                {
                    var parts = target.Split('.', 2);
                    if (parts.Length == 2 && Intervals.Contains(parts[1]))
                        yield return $"{where}: longer source intervals cannot be sold as a limit increase.";
                    if (amount <= 0 || parts.Length != 2 || !parent.Profiles.TryGetValue(parts[0], out var profile) ||
                        !options.Products.TryGetValue(parts[0], out var product) || !product.Tiers.TryGetValue(profile, out var tier) ||
                        tier.Limits?.GetValueOrDefault(parts[1]) is not int cap || cap > int.MaxValue - amount)
                        yield return $"{where}: {target} must increase a finite limit of {baseKey}.";
                }
            }
        }
    }
}
