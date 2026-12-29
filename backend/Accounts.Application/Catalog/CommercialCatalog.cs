using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Accounts.Application.Catalog;

/// <summary>A complete, installation-specific commercial document. File paths, secrets and load state stay outside.</summary>
public sealed record CatalogDocument(
    string? InstallationId,
    Dictionary<string, CatalogTierOptions> Tiers,
    Dictionary<string, CatalogProductOptions> Products,
    IReadOnlyDictionary<string, ProductDescriptor>? ProductDescriptors,
    CatalogBillingOptions? Billing)
{
    public static CatalogDocument Capture(CatalogOptions options) =>
        new(options.InstallationId, options.Tiers, options.Products, options.ProductDescriptors, options.Billing);

    public CatalogOptions Options() => new()
    {
        InstallationId = InstallationId, Tiers = Tiers, Products = Products, Billing = Billing,
        ProductDescriptors = ProductDescriptors
    };

    public string Revision() => CatalogHash.Of(Options());
}

/// <summary>The same release may be reviewed only in the intended installation, Stripe account and mode.</summary>
public sealed record CommercialScope(string Installation, string Environment, string? StripeAccount)
{
    [JsonIgnore] public string Key => Installation + "/" + Environment;
    [JsonIgnore] public bool Valid => CatalogOptionsValidator.ValidId(Installation) &&
        Environment is "test" or "production" && (StripeAccount == null ||
        System.Text.RegularExpressions.Regex.IsMatch(StripeAccount, @"\Aacct_[A-Za-z0-9]{1,64}\z"));
}

public sealed record CatalogProposal(
    int Version, string Id, CommercialScope Scope, string BaseRevision,
    string Audience, DateTimeOffset EffectiveAt, string Summary, CatalogDocument Catalog)
{
    public const int MaxBytes = 2 * 1024 * 1024;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 24
    };

    public static CatalogProposal Parse(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > MaxBytes)
            throw new InvalidDataException("The catalog exceeds 2 MiB.");
        var proposal = JsonSerializer.Deserialize<CatalogProposal>(text, Json);
        if (proposal is not { Version: 1 } || !CatalogOptionsValidator.ValidId(proposal.Id) ||
            !proposal.Scope.Valid || proposal.EffectiveAt.Offset != TimeSpan.Zero ||
            string.IsNullOrWhiteSpace(proposal.Summary) || proposal.Summary.Length > 500 ||
            proposal.Summary.Any(char.IsControl))
            throw new InvalidDataException("Invalid catalog review document.");
        return proposal;
    }

    public string Encode() => JsonSerializer.Serialize(this, Json);
    public static string Digest<T>(T value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));
}

public sealed record CommercialChange(string Kind, string Key, string Before, string After);
public sealed record CommercialAssessment(string[] Errors, CommercialChange[] Changes)
{
    public bool Valid => Errors.Length == 0;
}

/// <summary>
/// New buyers only. Compare a candidate to the same document with all permitted additions stripped out.
/// Everything else, including admission settings, meter rates and historic subscriber rights, stays frozen.
/// </summary>
public static class CommercialReview
{
    public static CommercialAssessment Assess(CatalogDocument baseline, CommercialScope scope,
        CatalogProposal proposal, DateTimeOffset now)
    {
        var errors = new List<string>();
        if (!scope.Valid || proposal.Scope != scope || proposal.BaseRevision != baseline.Revision())
            errors.Add("Wrong environment, account or active catalog revision.");
        if (proposal.Audience != "new-buyers")
            errors.Add("Existing subscriptions require an independent transition process.");
        if (proposal.Id == "baseline" || proposal.EffectiveAt <= now)
            errors.Add("Use a new identifier and a future effective time.");

        var options = proposal.Catalog.Options();
        if (CatalogOptionsValidator.Errors(options).Any())
            return new([.. errors, "The candidate failed catalog validation."], []);

        var changes = new List<CommercialChange>();
        var copy = JsonSerializer.Deserialize<CatalogDocument>(
            JsonSerializer.Serialize(proposal.Catalog, CatalogProposal.Json), CatalogProposal.Json)!;
        foreach (var (id, product) in copy.Products)
        {
            if (!baseline.Products.TryGetValue(id, out var previous)) continue;
            foreach (var key in product.Tiers.Keys.Except(previous.Tiers.Keys, StringComparer.Ordinal).ToList())
            {
                if (Tiers.All.Contains(key)) continue;
                var profile = product.Tiers[key];
                var terms = string.Join(", ", (profile.Features ?? []).Concat((profile.Limits ?? [])
                    .Select(limit => $"{limit.Key}={limit.Value?.ToString() ?? "unlimited"}")));
                changes.Add(new("New profile", id + "." + key, "", terms));
                product.Tiers.Remove(key);
            }
        }
        if (copy.Billing is { } next && baseline.Billing is { } prior)
        {
            foreach (var (key, item) in next.Items.ToList())
            {
                if (!prior.Items.TryGetValue(key, out var old))
                {
                    if (item.Retired || item.UnitAmountUsd <= 0 ||
                        decimal.Round(item.UnitAmountUsd, 2) != item.UnitAmountUsd || key != key.ToLowerInvariant())
                        errors.Add("Each new price must be active, lowercase and priced in positive whole cents.");
                    changes.Add(new("New price", key, "", Terms(item)));
                    next.Items.Remove(key);
                }
                else if (!old.Retired && item.Retired)
                {
                    changes.Add(new("Retire price", key, Terms(old), "Renewing customers retain the original terms."));
                    item.Retired = false;
                }
            }
        }
        if (!JsonNode.DeepEquals(JsonSerializer.SerializeToNode(baseline, CatalogProposal.Json),
                JsonSerializer.SerializeToNode(copy, CatalogProposal.Json)))
            errors.Add("Keep existing terms, products, settings, credits, meters and lookup keys. Add a new price and retire the old one.");
        if (changes.Count == 0) errors.Add("This release contains no new profiles or price changes.");
        if (changes.Any(c => c.Before.Length > 2000 || c.After.Length > 2000))
            errors.Add("A change exceeds the review display limit.");
        return new(errors.ToArray(), changes.ToArray());
    }

    private static string Terms(CatalogBillingItemOptions item)
    {
        var coverage = string.Join(", ", item.Profiles.Select(p => p.Key + "." + p.Value)
            .Concat(item.LimitIncreases.Select(l => l.Key + " +" + l.Value))
            .Concat(item.CompatibleWith ?? []));
        return FormattableString.Invariant(
            $"{item.Product} {item.Tier} v{item.Version} {item.Interval} {item.WorkspaceKind ?? (item.Tier == Tiers.Team ? "team" : "personal")} {(item.PerSeat ?? item.Tier == Tiers.Team ? "per seat" : "flat")}, {item.UnitAmountUsd:0.00} USD, {item.IncludedUsageUsd:0.00} included. {coverage}");
    }

    /// <summary>Contract totals only. No provider calls, taxes, discounts or customer identifiers.</summary>
    public static IEnumerable<CommercialChange> Preview(CatalogDocument document, int seats)
    {
        if (seats is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(seats));
        foreach (var (key, item) in document.Billing?.Items ?? [])
        {
            if (item.Retired) continue;
            var count = (item.PerSeat ?? item.Tier == Tiers.Team) ? seats : 1;
            yield return new("Plan", key, Terms(item), FormattableString.Invariant(
                $"{count} × {item.UnitAmountUsd:0.00} USD = {count * item.UnitAmountUsd:0.00} USD {item.Interval}, {count * item.IncludedUsageUsd:0.00} included."));
        }
    }

    /// <summary>Positive allowlist. Never serialize a catalog, billing item or rate card into a public projection.</summary>
    public static PublicPricing PublicSnapshot(CatalogProposal candidate)
    {
        var catalog = new ProductCatalog(candidate.Catalog.Options());
        var products = catalog.Products.Values.Where(p => p.OpenToAll && p.AcceptsSales)
            .ToDictionary(p => p.Key, StringComparer.Ordinal);
        var offers = new List<PublicOffer>();
        if (candidate.Scope.StripeAccount != null)
        {
            foreach (var item in catalog.Billing.Items.Values.Where(i => !i.Retired && !i.Custom && !i.AddOn))
            {
                var profiles = catalog.ProfilesOf(item);
                if (profiles.Count == 0 || profiles.Keys.Any(k => !products.ContainsKey(k))) continue;
                offers.Add(new(item.Product, item.Version, item.Tier, item.WorkspaceKind, item.PerSeat,
                    BillingCatalog.IntervalKey(item.Interval), item.UnitAmountMicros / 1_000_000m,
                    item.IncludedUsageMicros / 1_000_000m, profiles.Select(k =>
                        Profile(products[k.Key], k.Value)).ToArray()));
            }
        }
        var free = candidate.Catalog.Tiers[Tiers.Free];
        return new(1, catalog.Revision, candidate.EffectiveAt, catalog.Billing.Currency,
            new(free.TeamsPerOwner, free.IncludedUsagePersonalUsd, free.IncludedUsagePerSeatUsd),
            products.Values.Where(p => p.FreeEnabled).Select(p => Profile(p, Tiers.Free)).ToArray(), offers.ToArray());

        static PublicProfile Profile(CatalogProduct p, string key) =>
            new(p.Key, key, p.Tiers[key].Features, p.Tiers[key].Limits);
    }
}

public sealed record PublicProfile(string Product, string Profile, IReadOnlyList<string> Features,
    IReadOnlyDictionary<string, int?> Limits);
public sealed record PublicOffer(string Product, int Version, string Tier, string WorkspaceKind, bool PerSeat,
    string Interval, decimal Amount, decimal IncludedUsage, PublicProfile[] Coverage);
public sealed record PublicPricing(int Version, string CatalogRevision, DateTimeOffset EffectiveAt,
    string Currency, PublicFreeTerms FreeTerms, PublicProfile[] Free, PublicOffer[] Offers);
public sealed record PublicFreeTerms(int? TeamsPerOwner, decimal IncludedUsagePersonalUsd, decimal IncludedUsagePerSeatUsd);
