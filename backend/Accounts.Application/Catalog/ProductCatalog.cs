using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Catalog;

/// <summary>Tier keys, from least to most.</summary>
public static class Tiers
{
    public const string Free = "free";
    public const string Pro = "pro";
    public const string Team = "team";
    public const string Enterprise = "enterprise";

    public static readonly IReadOnlyList<string> All = [Free, Pro, Team, Enterprise];

    public static int Rank(string tier) => All.ToList().IndexOf(tier.ToLowerInvariant());
}

/// <param name="TeamsPerOwner">Teams on this tier that one person can own; null for any number.</param>
public sealed record CatalogTier(
    string Key, string Name, long IncludedPersonalMicros, long IncludedPerSeatMicros, int? TeamsPerOwner = null);

public sealed record CatalogProductTier(IReadOnlyList<string> Features, IReadOnlyDictionary<string, int?> Limits,
    string? Name = null, int Version = 1);

public sealed record CatalogMeter(string Key, string Product, string Unit, decimal UnitPriceUsd, string? Description);

public sealed record CatalogProduct(
    string Key,
    string Name,
    bool FreeEnabled,
    IReadOnlyDictionary<string, CatalogProductTier> Tiers,
    IReadOnlyDictionary<string, CatalogMeter> Meters)
{
    internal ConnectorScope[]? ConnectorScopes { get; init; }
    /// <summary>What people can sell in it. Whether they may is <c>Marketplace:CreatorProducts</c>.</summary>
    public MarketplaceDescriptor? Marketplace { get; init; }
    public string ProductId { get; init; } = Key;
    public string? ServingFeature { get; init; }
    public bool Publishes(string tier) => ServingFeature != null &&
        Tiers.TryGetValue(tier, out var definition) && definition.Features.Contains(ServingFeature);
    internal IReadOnlySet<string> PaidFeatures { get; init; } = new HashSet<string>();
    internal IReadOnlyDictionary<string, LimitRule> LimitRules { get; init; } = new Dictionary<string, LimitRule>();
    public bool Listed { get; init; } = true;
    public bool ConnectorsEnabled { get; init; } = true;
    internal IReadOnlySet<string> Invited { get; init; } = new HashSet<string>();
    internal IReadOnlySet<string> Approved { get; init; } = new HashSet<string>();
    internal IReadOnlySet<string> Operators { get; init; } = new HashSet<string>();
    public bool Admits(string subject) => Operators.Contains(subject) || Admission switch
    {
        "open" => true,
        "invite" => Invited.Contains(subject),
        "approval" => Approved.Contains(subject),
        _ => false
    };
    public string Admission { get; init; } = "open";
    public string CommerceState { get; init; } = "active";
    /// <summary>Listed, and nobody has to be let in.</summary>
    public bool OpenToAll => Listed && Admission == "open";
    public bool AcceptsSales => CommerceState == "active";
    public bool Suspended => CommerceState is "suspended" or "retired";
}

/// <summary>
/// The validated catalog, built once from <see cref="CatalogOptions"/>. Keys are lowercase; products, tiers,
/// features, limits and meters come out in a stable (sorted) order.
/// </summary>
public sealed class ProductCatalog
{
    public ProductCatalog(IOptions<CatalogOptions> options) : this(options.Value)
    {
    }

    public ProductCatalog(CatalogOptions options)
    {
        var errors = CatalogOptionsValidator.Errors(options).ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("Invalid catalog: " + string.Join(" ", errors));

        TierDefinitions = options.Tiers.ToDictionary(
            t => t.Key.ToLowerInvariant(),
            t => new CatalogTier(
                t.Key.ToLowerInvariant(),
                string.IsNullOrWhiteSpace(t.Value.Name) ? Capitalize(t.Key) : t.Value.Name!,
                Money.ToMicros(t.Value.IncludedUsagePersonalUsd),
                Money.ToMicros(t.Value.IncludedUsagePerSeatUsd),
                t.Value.TeamsPerOwner));

        Products = options.Products
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => BuildProduct(p.Key, p.Value, options.Descriptors[p.Value.ProductId ?? p.Key]))
            .ToDictionary(p => p.Key);

        HasInstanceBindings = options.Products.Values.Any(p => p.ProductId != null);
        ScopePaymentDates = HasInstanceBindings || options.ProductDescriptors != null;
        Billing = BillingCatalog.From(options);
        Revision = CatalogHash.Of(options);
        ClaimsRevision = CatalogHash.OfClaims(options);
        InstallationId = options.InstallationId;
    }

    public IReadOnlyDictionary<string, CatalogTier> TierDefinitions { get; }

    public IReadOnlyDictionary<string, CatalogProduct> Products { get; }

    /// <summary>What can be bought (empty when the catalog has no <c>Billing</c> section).</summary>
    public BillingCatalog Billing { get; }
    public bool HasInstanceBindings { get; }
    internal bool ScopePaymentDates { get; }
    public bool TracksServing(string instance) => FindProduct(instance)?.ServingFeature != null;

    /// <summary>What the catalog says (<see cref="CatalogHash.Of"/>).</summary>
    public string Revision { get; }

    /// <summary>What claims contain of it (<see cref="CatalogHash.OfClaims"/>).</summary>
    public string ClaimsRevision { get; }

    /// <summary>Stable prefix of this installation's Stripe resources.</summary>
    public string? InstallationId { get; }

    public IReadOnlyDictionary<string, string> ProfilesOf(BillingItem item) =>
        item.Custom ? item.Profiles : ProductsOf(item).ToDictionary(p => p, _ => item.Tier, StringComparer.Ordinal);

    /// <summary>The products an item covers: its product, or every product for All Apps.</summary>
    public IReadOnlyList<string> ProductsOf(BillingItem item) =>
        item.Custom ? item.Profiles.Keys.Order(StringComparer.Ordinal).ToList() :
        item.IsAllApps ? Products.Keys.ToList() : [item.Product];

    /// <summary>A product's display name, "All Apps" for the bundle.</summary>
    public string ProductName(string key) =>
        key == BillingCatalog.AllApps ? "All Apps" : FindProduct(key)?.Name ??
        Billing.Items.Values.FirstOrDefault(i => i.Product == key && i.Custom)?.Name ?? key;

    public CatalogProduct? FindProduct(string? key) =>
        key is not null && Products.TryGetValue(key.ToLowerInvariant(), out var product) ? product : null;

    public CatalogMeter? FindMeter(string product, string? meter) =>
        meter is not null && FindProduct(product)?.Meters.TryGetValue(meter.ToLowerInvariant(), out var found) == true
            ? found
            : null;

    private static CatalogProduct BuildProduct(string key, CatalogProductOptions options, ProductDescriptor descriptor) =>
        new(
            key,
            string.IsNullOrWhiteSpace(options.Name) ? Capitalize(key) : options.Name!,
            options.FreeEnabled,
            options.Tiers.ToDictionary(t => t.Key.ToLowerInvariant(), t => BuildTier(t.Value)),
            options.Meters.ToDictionary(
                m => m.Key.ToLowerInvariant(),
                m => new CatalogMeter(m.Key.ToLowerInvariant(), key, m.Value.Unit, m.Value.UnitPriceUsd, m.Value.Description)))
        {
            ProductId = descriptor.Id,
            ConnectorScopes = descriptor.ConnectorScopes,
            Marketplace = descriptor.Marketplace,
            ServingFeature = descriptor.ServingFeature,
            PaidFeatures = descriptor.PaidFeatures.ToHashSet(StringComparer.Ordinal),
            LimitRules = new Dictionary<string, LimitRule>(descriptor.LimitRules, StringComparer.Ordinal),
            Listed = options.Listed && options.CommerceState != "retired",
            ConnectorsEnabled = options.ConnectorsEnabled,
            Invited = options.InvitedSubjects.ToHashSet(StringComparer.Ordinal),
            Approved = options.ApprovedSubjects.ToHashSet(StringComparer.Ordinal),
            Operators = options.OperatorSubjects.ToHashSet(StringComparer.Ordinal),
            Admission = options.Admission,
            CommerceState = options.CommerceState
        };

    private static CatalogProductTier BuildTier(CatalogProductTierOptions options) =>
        new((options.Features ?? []).Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim())
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            new SortedDictionary<string, int?>(
                (options.Limits ?? []).ToDictionary(l => l.Key.ToLowerInvariant(), l => l.Value), StringComparer.Ordinal),
            options.Name, options.Version);

    private static string Capitalize(string key) =>
        key.Length == 0 ? key : char.ToUpperInvariant(key[0]) + key[1..].ToLowerInvariant();
}

/// <summary>Fails startup on a catalog that can't be used (fail-fast configuration).</summary>
public sealed class CatalogOptionsValidator : IValidateOptions<CatalogOptions>
{
    public ValidateOptionsResult Validate(string? name, CatalogOptions options)
    {
        var errors = Errors(options).ToList();
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    internal static bool ValidId(string? value) => value is not null &&
        System.Text.RegularExpressions.Regex.IsMatch(value, @"\A[a-z][a-z0-9_-]{0,39}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public const decimal MaxUnitPriceUsd = 1000m;

    public static IEnumerable<string> Errors(CatalogOptions options)
    {
        var path = options.SourcePath ?? CatalogOptions.DefaultPath;
        if (options.LoadError is not null)
        {
            yield return $"The catalog file {path} can't be read: {options.LoadError}";
            yield break;
        }

        if (options.InstallationId is { } id && !ValidId(id))
            yield return "Catalog:InstallationId must be a stable lowercase identifier of at most 40 characters.";

        foreach (var tier in Tiers.All)
        {
            if (!options.Tiers.ContainsKey(tier))
                yield return $"Catalog:Tiers:{tier} is missing.";
        }

        foreach (var (key, tier) in options.Tiers)
        {
            if (!ValidId(key))
                yield return $"Catalog:Tiers:{key} must be a lowercase identifier.";
            if (tier.IncludedUsagePersonalUsd < 0 || tier.IncludedUsagePerSeatUsd < 0)
                yield return $"Catalog:Tiers:{key} has negative included usage.";
            if (tier.TeamsPerOwner < 1)
                yield return $"Catalog:Tiers:{key}:TeamsPerOwner must be at least 1 (use null for any number).";
            if (tier.IncludedUsagePersonalUsd > 1_000_000 || tier.IncludedUsagePerSeatUsd > 1_000_000)
                yield return $"Catalog:Tiers:{key} has more than 1,000,000 USD of included usage.";
        }

        if (options.Products.Count == 0)
            yield return "Catalog:Products is empty.";

        var invalidDescriptors = false;
        foreach (var (key, descriptor) in options.Descriptors)
        {
            if (descriptor is null)
            {
                invalidDescriptors = true;
                yield return $"Catalog:ProductDescriptors:{key} must be a descriptor.";
                continue;
            }
            foreach (var error in descriptor.Errors(key))
            {
                invalidDescriptors = true;
                yield return error;
            }
        }
        if (invalidDescriptors)
            yield break;

        var typed = options.Products.Values.Any(p => p.ProductId != null);
        if (typed && options.Billing?.Items.Values.Any(i => string.Equals(i.Product?.Trim(), BillingCatalog.AllApps,
                StringComparison.OrdinalIgnoreCase)) == true)
            yield return "Catalog:Billing:Items can't sell All Apps for instances: name each bundle's instances in an offer's Profiles.";

        foreach (var (key, product) in options.Products)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(key, "^[a-z][a-z0-9-]*$"))
                yield return $"Catalog:Products:{key}: product keys are lowercase letters, digits and hyphens.";
            if (product.FreeEnabled && !product.Tiers.ContainsKey(Tiers.Free))
                yield return $"Catalog:Products:{key} has FreeEnabled but no free tier.";
            foreach (var tierKey in product.Tiers.Keys)
            {
                if (!ValidId(tierKey))
                    yield return $"Catalog:Products:{key}:Tiers:{tierKey} must be a lowercase identifier.";
            }
            var productId = product.ProductId ?? key;
            if (!typed && (product.Admission != "open" || product.CommerceState != "active" ||
                    !product.Listed || !product.ConnectorsEnabled || product.InvitedSubjects.Length > 0 ||
                    product.ApprovedSubjects.Length > 0 || product.OperatorSubjects.Length > 0))
                yield return $"Catalog:Products:{key} requires an instance ProductId for instance policy.";
            if (!options.Descriptors.TryGetValue(productId, out var descriptor) ||
                !ProductDescriptor.ValidName(key, productId) ||
                options.Descriptors.ContainsKey(key) && productId != key)
            {
                yield return $"Catalog:Products:{key} needs an unreserved instance ID and a supported ProductId.";
                continue;
            }
            if (product.InvitedSubjects.Concat(product.ApprovedSubjects).Concat(product.OperatorSubjects)
                .Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 255 || s != s.Trim() || s.Any(char.IsControl)))
                yield return $"Catalog:Products:{key} has an invalid subject.";
            if (product.Admission is not ("open" or "invite" or "approval" or "closed") ||
                product.CommerceState is not ("active" or "closed" or "suspended" or "retired"))
                yield return $"Catalog:Products:{key} has an invalid admission or commerce state.";
            var required = options.RequiredLimits(productId, product).ToArray();
            if (required.Contains(Jagveer.Platform.Contracts.Accounts.ProductClaim.Usage))
                yield return $"Catalog:Products:{key}:RequiredLimits: usage is reserved for operator grants.";
            var strict = options.ProductDescriptors != null;
            foreach (var (tierKey, tier) in product.Tiers)
            {
                if (tier.Version < 1 || tier.Name is { Length: > 100 })
                    yield return $"Catalog:Products:{key}:Tiers:{tierKey} needs a positive version and a short label.";
                if (strict && tier.Features?.Except(descriptor.Features).Any() == true)
                    yield return $"Catalog:Products:{key}:Tiers:{tierKey} includes an undeclared feature.";
                foreach (var (feature, prerequisites) in descriptor.FeatureRequirements)
                    if (tier.Features?.Contains(feature) == true && prerequisites.Except(tier.Features).Any())
                        yield return $"Catalog:Products:{key}:Tiers:{tierKey} lacks a prerequisite for {feature}.";
                if (strict && tierKey == Tiers.Free && tier.Features?.Intersect(descriptor.PaidFeatures).Any() == true)
                    yield return $"Catalog:Products:{key}:Tiers:{tierKey} includes a paid feature.";
                foreach (var limitKey in required)
                    if (tier.Limits?.ContainsKey(limitKey) != true)
                        yield return $"Catalog:Products:{key}:Tiers:{tierKey} is missing {limitKey} (use null for unlimited).";
                foreach (var (limit, value) in tier.Limits ?? new Dictionary<string, int?>())
                {
                    if (limit == Jagveer.Platform.Contracts.Accounts.ProductClaim.Usage)
                        yield return $"Catalog:Products:{key}:Tiers:{tierKey}:Limits: usage is reserved for operator grants.";
                    if (!ValidId(limit))
                        yield return $"Catalog:Products:{key}:Tiers:{tierKey}:Limits:{limit} must be a lowercase identifier.";
                    if (strict && !required.Contains(limit))
                        yield return $"Catalog:Products:{key}:Tiers:{tierKey}:Limits:{limit} is undeclared.";
                    if (descriptor.LimitRules.TryGetValue(limit, out var rule) && !rule.Accepts(value))
                        yield return $"Catalog:Products:{key}:Tiers:{tierKey}:Limits:{limit} must be from {rule.Minimum} to {rule.Maximum}" +
                            (rule.AllowUnlimited ? " or null." : ".");
                    if (value < 0)
                        yield return $"Catalog:Products:{key}:Tiers:{tierKey}:Limits:{limit} is negative (use null for unlimited).";
                }
            }
            foreach (var (meterKey, meter) in product.Meters)
            {
                if (!meterKey.StartsWith(key + ".", strict ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                    yield return $"Catalog:Products:{key}:Meters:{meterKey} must be named {key}.<meter>.";
                else if (strict)
                {
                    var declaredKey = productId + meterKey[key.Length..];
                    if (!descriptor.Meters.Contains(declaredKey) ||
                        descriptor.MeterUnits.TryGetValue(declaredKey, out var unit) && meter.Unit != unit)
                        yield return $"Catalog:Products:{key}:Meters:{meterKey} has an undeclared meter or incorrect unit.";
                }
                if (meter.UnitPriceUsd < 0 || meter.UnitPriceUsd > MaxUnitPriceUsd)
                    yield return $"Catalog:Products:{key}:Meters:{meterKey} needs a UnitPriceUsd from 0 to {MaxUnitPriceUsd}.";
                if (string.IsNullOrWhiteSpace(meter.Unit))
                    yield return $"Catalog:Products:{key}:Meters:{meterKey} needs a Unit.";
            }
        }

        foreach (var error in BillingCatalog.Errors(options))
            yield return error;
    }
}
