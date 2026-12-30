using System.Text.Json;
using System.Text.Json.Serialization;
using Jagveer.Platform.Runtime;

namespace Accounts.Application.Catalog;

/// <summary>App-owned deploy/product.json. Describes capabilities, never prices or grants.</summary>
public sealed record ProductDescriptor
{
    public int SchemaVersion { get; init; } = 1;
    public required string Id { get; init; }
    public required string[] Features { get; init; }
    public required string[] Limits { get; init; }
    public required string[] Meters { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ConnectorScope[]? ConnectorScopes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MarketplaceDescriptor? Marketplace { get; init; }
    public string? ServingFeature { get; init; }
    public string[] PaidFeatures { get; init; } = [];
    public Dictionary<string, string[]> FeatureRequirements { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, LimitRule> LimitRules { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> MeterUnits { get; init; } = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };

    // Pre-registry catalogs continue to use the original six release descriptors. An explicit
    // registry is complete in its own right and never loads or merges these defaults.
    internal static readonly Lazy<IReadOnlyDictionary<string, ProductDescriptor>> Legacy = new(() =>
        JsonSerializer.Deserialize<Dictionary<string, ProductDescriptor>>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Catalog", "ProductDescriptors.json")), Json)
        ?? throw new InvalidDataException("Missing product descriptors."));

    internal static IReadOnlyDictionary<string, ProductDescriptor> Read(JsonElement element) =>
        element.Deserialize<Dictionary<string, ProductDescriptor>>(Json)
        ?? throw new InvalidDataException("ProductDescriptors must be a map of product descriptors.");

    // Reserve what Administration and Support are called in tokens and settings alongside the platform names.
    internal static bool ValidName(string key, string product) =>
        key is not ("administrator" or "administration" or "administration-api" or "support" or "support-api") && InstanceNames.IsValid(key, product);

    internal IEnumerable<string> Errors(string key)
    {
        var path = $"Catalog:ProductDescriptors:{key}";
        if (SchemaVersion != 1 || key != Id || !ValidName(key, key))
            yield return $"{path} needs schema version 1 and a matching, unreserved product ID.";
        if (!Unique(Features) || !Unique(Limits) || !Limits.Contains("members") ||
            Limits.Contains(Jagveer.Platform.Contracts.Accounts.ProductClaim.Usage))
            yield return $"{path} needs unique feature and limit names, including the members limit. Usage is reserved.";
        if (ConnectorScopes is { Length: > 0 } scopes &&
            (scopes.Length > 24 || scopes.Any(s => s == null || !s.Valid(key, Features)) ||
             scopes.Select(s => s.Scope).Distinct(StringComparer.Ordinal).Count() != scopes.Length ||
             !scopes.Any(s => s.Scope == key + ".read")))
            yield return $"{path}:connectorScopes requires distinct, explained local scopes, including read, with declared feature gates.";
        if (Marketplace is { Valid: false })
            yield return $"{path}:marketplace needs distinct item types with a name. sellAt is a path, page a path with one {{id}}, and taxCode one of Stripe's (txcd_...).";
        if (!Unique(PaidFeatures) || PaidFeatures.Except(Features).Any() ||
            ServingFeature != null && (!Features.Contains(ServingFeature) || PaidFeatures.Contains(ServingFeature)))
            yield return $"{path} must declare each paid feature and a separate serving feature when applicable.";
        foreach (var (feature, required) in FeatureRequirements)
            if (!Features.Contains(feature) || required is null || !Unique(required) || required.Contains(feature) ||
                required.Except(Features).Any() || required.Intersect(PaidFeatures).Any())
                yield return $"{path}:featureRequirements:{feature} needs distinct, declared prerequisites available to grants.";
        if (Meters.Distinct().Count() != Meters.Length || Meters.Any(meter => meter == null ||
            !meter.StartsWith(key + ".", StringComparison.Ordinal) || !CatalogOptionsValidator.ValidId(meter[(key.Length + 1)..])) ||
            MeterUnits.Any(pair => !Meters.Contains(pair.Key) || !CatalogOptionsValidator.ValidId(pair.Value)))
            yield return $"{path} needs unique product-qualified meters and units for declared meters only.";
        foreach (var (limit, rule) in LimitRules)
            if (!Limits.Contains(limit) || rule == null || rule.Minimum < 0 || rule.Maximum < rule.Minimum ||
                rule.Unit != null && !CatalogOptionsValidator.ValidId(rule.Unit) || limit == "members" && rule.LowerIsBetter)
                yield return $"{path}:limitRules:{limit} needs a declared limit, valid unit, bounds and direction.";
    }

    private static bool Unique(string[] keys) => keys.All(CatalogOptionsValidator.ValidId) &&
        keys.Distinct(StringComparer.Ordinal).Count() == keys.Length;
}

/// <summary>A lower minimum interval grants more. An absent bound means the full nonnegative integer range.</summary>
public sealed record LimitRule
{
    public string? Unit { get; init; }
    public int Minimum { get; init; }
    public int Maximum { get; init; } = int.MaxValue;
    public bool AllowUnlimited { get; init; } = true;
    public bool LowerIsBetter { get; init; }
    public bool AllowAddOn { get; init; } = true;
    public bool Stackable { get; init; } = true;

    internal bool Accepts(int? value) => value is int cap ? cap >= Minimum && cap <= Maximum : AllowUnlimited;
}
