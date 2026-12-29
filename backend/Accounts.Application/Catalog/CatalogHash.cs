using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Accounts.Application.Catalog;

/// <summary>SHA-256 hashes of what a catalog says, not of its file's bytes.</summary>
public static class CatalogHash
{
    // Defaults are left out, so a release that only adds an option doesn't look like a change.
    private static readonly JsonSerializerOptions ClaimsJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

    /// <summary>Everything: tiers, products and billing.</summary>
    public static string Of(CatalogOptions catalog) =>
        catalog.ProductDescriptors == null
            ? Hash(JsonSerializer.Serialize(new { catalog.InstallationId, catalog.Tiers, catalog.Products, catalog.Billing }))
            : Hash(JsonSerializer.Serialize(new { catalog.InstallationId, catalog.Tiers, catalog.Products, catalog.Billing, catalog.ProductDescriptors }));

    /// <summary>
    /// The catalog without what never reaches a claim: names, prices, included usage, meters, credit packs and
    /// on-demand prices. Anything else counts, so a new kind of setting raises the claim revisions unless it is
    /// listed here.
    /// </summary>
    public static string OfClaims(CatalogOptions catalog)
    {
        var content = JsonSerializer.SerializeToNode(
            new
            {
                catalog.InstallationId, catalog.Products, catalog.Billing?.Items,
                PaidFeatures = catalog.ProductDescriptors?.ToDictionary(p => p.Key, p => p.Value.PaidFeatures)
            }, ClaimsJson)!;
        foreach (var product in Entries(content[nameof(catalog.Products)]))
        {
            Remove(product, nameof(CatalogProductOptions.Name), nameof(CatalogProductOptions.Meters));
            foreach (var tier in Entries(product[nameof(CatalogProductOptions.Tiers)]))
                Remove(tier, nameof(CatalogProductTierOptions.Name));
        }
        foreach (var item in Entries(content[nameof(CatalogBillingOptions.Items)]))
            Remove(item, nameof(CatalogBillingItemOptions.Name), nameof(CatalogBillingItemOptions.UnitAmountUsd),
                nameof(CatalogBillingItemOptions.IncludedUsageUsd));
        return Hash(content.ToJsonString());

        static IEnumerable<JsonObject> Entries(JsonNode? map) => (map as JsonObject)?.Select(e => e.Value).OfType<JsonObject>() ?? [];
        static void Remove(JsonObject entry, params string[] names)
        {
            foreach (var name in names)
                entry.Remove(name);
        }
    }

    /// <summary>Who has no limits (<see cref="Entitlements.WithoutLimits"/>), in any order.</summary>
    public static string OfPeople(IEnumerable<string> subs) =>
        Hash(JsonSerializer.Serialize(subs.Order(StringComparer.Ordinal)));

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
