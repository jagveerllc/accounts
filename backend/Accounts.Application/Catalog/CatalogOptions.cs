using System.Text;
using System.Text.Json;

namespace Accounts.Application.Catalog;

/// <summary>
/// The catalog: products, tiers and the rate card, the only place prices live (saas-design.md 12.3). It is its own JSON
/// file (<c>Catalog:Path</c>), read whole and never merged with appsettings.
/// </summary>
public sealed class CatalogOptions
{
    /// <summary>Configuration key of the catalog file's path (relative to the content root).</summary>
    public const string PathKey = "Catalog:Path";

    public const string DefaultPath = "config/catalog.json";

    /// <summary>The file the catalog was read from. Set by the loader, not by the file.</summary>
    public string? SourcePath { get; set; }

    /// <summary>Why the file couldn't be read. Set by the loader.</summary>
    public string? LoadError { get; set; }

    /// <summary>Stable prefix of the Stripe resources <c>stripe-bootstrap</c> creates. Never change it once they exist.</summary>
    public string? InstallationId { get; set; }

    /// <summary>Explicit registries replace the compatibility set. BindFile parses their closed schema directly.</summary>
    public IReadOnlyDictionary<string, ProductDescriptor>? ProductDescriptors { get; internal set; }

    internal IReadOnlyDictionary<string, ProductDescriptor> Descriptors => ProductDescriptors ?? ProductDescriptor.Legacy.Value;

    internal IEnumerable<string> RequiredLimits(string productId, CatalogProductOptions product) =>
        (Descriptors.GetValueOrDefault(productId)?.Limits ?? []).Union(product.RequiredLimits ?? [], StringComparer.Ordinal);

    // API and Stripe bootstrap bind the same bytes. Configuration binding alone silently drops
    // unknown fields and coerces strings to numbers, unsafe for a product contract.
    public void BindFile(string path, Action<Stream> bind)
    {
        var json = File.ReadAllText(path);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, AllowDuplicateProperties = false
        });
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        bind(stream);
        foreach (var field in document.RootElement.EnumerateObject())
        {
            if (!field.Name.Equals(nameof(ProductDescriptors), StringComparison.OrdinalIgnoreCase))
                continue;
            if (ProductDescriptors != null)
                throw new InvalidDataException("ProductDescriptors must only be specified once.");
            ProductDescriptors = ProductDescriptor.Read(field.Value);
        }
    }

    public Dictionary<string, CatalogTierOptions> Tiers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, CatalogProductOptions> Products { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What can be bought, named by Stripe price lookup keys (no Stripe IDs). Optional without billing.</summary>
    public CatalogBillingOptions? Billing { get; set; }
}

/// <summary>
/// The paid side of the catalog. Prices are named by Stripe lookup key; Stripe holds the amounts the account center
/// shows and charges (<c>scripts/stripe-bootstrap</c> creates them from <see cref="CatalogBillingItemOptions.UnitAmountUsd"/>).
/// </summary>
public sealed class CatalogBillingOptions
{
    /// <summary>Lowercase ISO currency of every price. Default <c>usd</c>.</summary>
    public string Currency { get; set; } = "usd";

    /// <summary>Where "Contact us" for Enterprise points (Enterprise is contact-only).</summary>
    public string? ContactUrl { get; set; }

    /// <summary>
    /// Subscription items by lookup key, e.g. <c>chaox_pro_monthly</c> or <c>all_apps_team_yearly</c>: a product
    /// (or <c>all-apps</c>) × tier (<c>pro</c> or <c>team</c>) × interval.
    /// </summary>
    public Dictionary<string, CatalogBillingItemOptions> Items { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One-time credit top-ups by lookup key, e.g. <c>credit_pack_50</c>.</summary>
    public Dictionary<string, CatalogCreditPackOptions> CreditPacks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public CatalogOnDemandOptions? OnDemand { get; set; }
}

public sealed class CatalogBillingItemOptions
{
    /// <summary>An offer: Product is a stable offer ID and Profiles maps each product to its exact profile key.
    /// Replace a price with a new lookup key and retire the old one to keep existing subscribers.</summary>
    public string? Name { get; set; }
    public int Version { get; set; } = 1;
    public bool Retired { get; set; }

    internal bool IsOffer => WorkspaceKind != null || PerSeat != null || Profiles.Count > 0 ||
        CompatibleWith != null || LimitIncreases.Count > 0;
    public string? WorkspaceKind { get; set; }
    public bool? PerSeat { get; set; }
    public Dictionary<string, string> Profiles { get; set; } = new(StringComparer.Ordinal);
    public List<string>? CompatibleWith { get; set; }
    public Dictionary<string, int> LimitIncreases { get; set; } = new(StringComparer.Ordinal);

    /// <summary>A product key or <c>all-apps</c> (every product; not with instances), or an offer's stable ID.</summary>
    public string Product { get; set; } = string.Empty;

    /// <summary><c>pro</c> (flat, Personal workspaces) or <c>team</c> (per seat, Team workspaces).</summary>
    public string Tier { get; set; } = string.Empty;

    /// <summary><c>monthly</c> or <c>yearly</c>.</summary>
    public string Interval { get; set; } = string.Empty;

    /// <summary>
    /// The price per seat (Team) or flat (Pro) per interval, in USD. Only <c>stripe-bootstrap</c> uses it to create the
    /// Stripe price; at runtime the price comes from Stripe.
    /// </summary>
    public decimal UnitAmountUsd { get; set; }

    /// <summary>Included usage this item adds per seat (Team) or flat (Pro) per billing period, in USD.</summary>
    public decimal IncludedUsageUsd { get; set; }
}

public sealed class CatalogCreditPackOptions
{
    /// <summary>Credit added to the workspace, in USD.</summary>
    public decimal CreditUsd { get; set; }

    /// <summary>What it costs, in USD (bootstrap only; Stripe holds the price). Defaults to <see cref="CreditUsd"/>.</summary>
    public decimal? PriceUsd { get; set; }
}

public sealed class CatalogOnDemandOptions
{
    /// <summary>The Stripe billing meter's <c>event_name</c>. Meter events carry whole cents.</summary>
    public string MeterEventName { get; set; } = "on_demand_usage";

    /// <summary>
    /// Lookup keys of the metered prices (1 cent per unit) by interval: a subscription's prices share one interval,
    /// so monthly and yearly plans each need one. Default <c>on_demand_usage</c> and <c>on_demand_usage_yearly</c>.
    /// </summary>
    public Dictionary<string, string> Prices { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>What a tier gives a workspace regardless of product.</summary>
public sealed class CatalogTierOptions
{
    public string? Name { get; set; }

    /// <summary>
    /// Teams on this tier that one person can own; null for any number. For Free: each Team has the tier's limits of its
    /// own, so without a number a person could have any amount for nothing.
    /// </summary>
    public int? TeamsPerOwner { get; set; }

    /// <summary>
    /// Included usage per period for a Personal workspace on this tier, in USD (Free's allowance). Team
    /// workspaces get none of it, so creating many free teams can't multiply it (saas-design.md 12.15).
    /// </summary>
    public decimal IncludedUsagePersonalUsd { get; set; }

    /// <summary>
    /// Included usage each seat adds per period, in USD (0 on Free, whose Teams get none). Billing replaces
    /// this with per-subscription-item amounts.
    /// </summary>
    public decimal IncludedUsagePerSeatUsd { get; set; }
}

public sealed class CatalogProductOptions
{
    /// <summary>The map key identifies the instance. An omitted type preserves a v1 product's own ID.</summary>
    public string? ProductId { get; set; }
    public bool Listed { get; set; } = true;
    public bool ConnectorsEnabled { get; set; } = true;
    public string[] InvitedSubjects { get; set; } = [];
    public string[] ApprovedSubjects { get; set; } = [];
    public string[] OperatorSubjects { get; set; } = [];
    public string Admission { get; set; } = "open";
    public string CommerceState { get; set; } = "active";

    public string? Name { get; set; }

    /// <summary>When true (the default) every workspace gets this product's Free tier without a subscription.</summary>
    public bool FreeEnabled { get; set; } = true;

    /// <summary>Required cap names in every profile. Null is explicitly unlimited.</summary>
    public List<string>? RequiredLimits { get; set; }

    /// <summary>Features and limits per tier key. Use a new key when changing a grandfathered profile.</summary>
    public Dictionary<string, CatalogProductTierOptions> Tiers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The rate card: meter name (<c>{product}.{meter}</c>) to unit and price.</summary>
    public Dictionary<string, CatalogMeterOptions> Meters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class CatalogProductTierOptions
{
    public string? Name { get; set; }
    public int Version { get; set; } = 1;

    /// <summary>Feature flags the apps check, for example <c>cloud</c>. Not initialised: the binder appends to lists.</summary>
    public List<string>? Features { get; set; }

    /// <summary>Caps on counts, for example <c>projects</c> or <c>members</c>. <c>null</c> means unlimited.</summary>
    public Dictionary<string, int?>? Limits { get; set; }
}

public sealed class CatalogMeterOptions
{
    /// <summary>The unit a quantity is counted in, for example <c>token</c> or <c>second</c>.</summary>
    public string Unit { get; set; } = string.Empty;

    /// <summary>USD per unit.</summary>
    public decimal UnitPriceUsd { get; set; }

    public string? Description { get; set; }
}
