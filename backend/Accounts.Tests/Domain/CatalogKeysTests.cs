using Accounts.Application.Catalog;
using Accounts.Application.ClaimSync;
using Accounts.Application.Entitlements;
using Accounts.Domain.Workspaces;
using Accounts.Tests.TestSupport;
using FluentAssertions;

namespace Accounts.Tests.Domain;

/// <summary>
/// The example catalog uses exactly the feature, limit and meter names each product documents in its
/// docs/workspaces.md. A wrong name wouldn't fail anywhere else: the product would never see the feature, ignore the
/// limit, or get 400 <c>unknown-meter</c> for its usage. The lists below are copied from those docs; change them
/// together.
/// </summary>
public class CatalogKeysTests
{
    private sealed record Documented(string[] Features, string[] Limits, string[] Meters);

    private static readonly Dictionary<string, Documented> Products = new()
    {
        // arxtic docs/workspaces.md ("Arxtic's keys") and EntitlementKeys.cs
        ["arxtic"] = new(
            ["ai", "public_pages", "agents", "source_hooks"],
            ["projects", "members", "live_sections", "guests", "storage_mb", "min_check_interval", "monthly_delivery_mb"],
            ["ai_tokens"]),
        // biostox docs/workspaces.md
        ["biostox"] = new(["ai", "agents"], ["members"], ["ai_tokens"]),
        // caxadia docs/workspaces.md
        ["caxadia"] = new(["ai", "paid_badge", "long_form", "team_publishing", "agent_members"],
            ["members", "spaces", "storage_mb", "monthly_delivery_mb"], ["ai_tokens"]),
        // chaox docs/workspaces.md (0.3: no gpu or plugins features, no cloud_gpu_<type>_seconds meters)
        ["chaox"] = new(
            ["ai", "cloud"],
            ["members", "simulations", "concurrent_cloud_runs", "max_run_minutes", "run_retention_days", "max_sweep_runs",
             "storage_mb", "monthly_delivery_mb"],
            ["ai_tokens", "cloud_cpu_seconds"]),
        // ayrport docs/workspaces.md ("Accounts", "Limits", "Usage"): publish_games is the capability the entitlement API
        // checks; Ayrport reads the limits, and members is the control plane's own.
        ["ayrport"] = new(
            ["ai", "publish_games"],
            ["games", "published_games", "upload_bytes_mb", "retained_bytes_mb", "monthly_delivery_mb", "members"],
            ["ai_tokens"]),
        // xygnal docs/workspaces.md
        ["xygnal"] = new(
            ["ai", "agents"],
            ["members", "products", "sources", "contacts", "events", "messages", "source_interval_hours"],
            ["ai_tokens", "grounding_queries"])
    };

    private static CatalogOptions Example()
    {
        var options = new CatalogOptions();
        Accounts.Api.Startup.CatalogFile.LoadInto(options, AccountsApiFactory.CatalogPath);
        return options;
    }

    public static TheoryData<string> ProductKeys => new(Products.Keys);

    [Fact]
    public void TheExampleCatalog_HasTheDocumentedProducts()
    {
        Example().Products.Keys.Should().BeEquivalentTo(Products.Keys);
    }

    [Theory]
    [MemberData(nameof(ProductKeys))]
    public void TheExampleCatalog_UsesOnlyTheDocumentedNames(string product)
    {
        var documented = Products[product];
        var options = Example().Products[product];

        var features = options.Tiers.Values.SelectMany(t => t.Features ?? []).Distinct().ToList();
        features.Should().BeSubsetOf(documented.Features, "features must be ones {0} documents", product);
        features.Should().BeEquivalentTo(documented.Features, "every documented feature is sold in some tier");
        foreach (var (tier, definition) in options.Tiers)
            (definition.Limits ?? []).Keys.Should().BeEquivalentTo(documented.Limits,
                "{0} {1} names every documented limit (null for unlimited) and no other", product, tier);
        options.Meters.Keys.Select(k => k[(product.Length + 1)..]).Should().BeEquivalentTo(documented.Meters,
            "every documented meter needs a price, and {0} reports no other", product);
    }

    [Theory]
    [InlineData("free", 5120)]
    [InlineData("pro", 51200)]
    [InlineData("team", 102400)]
    [InlineData("enterprise", null)]
    public void Arxtic_StorageIsExplicitInTheClaim(string tier, int? limit)
    {
        var definition = new ProductCatalog(Example()).Products["arxtic"].Tiers[tier];
        var entitlement = new ProductEntitlement("arxtic", tier, definition.Features, definition.Limits);
        var claim = WorkspacesClaimBuilder.ProductEntry(WorkspaceKind.Team, entitlement);
        if (limit is { } mb)
        {
            claim.Limits["storage_mb"].Should().Be(mb);
            claim.Unlimited.Should().NotContain("storage_mb");
        }
        else
        {
            claim.Limits.Should().NotContainKey("storage_mb");
            claim.Unlimited.Should().Contain("storage_mb");
        }
    }

    /// <summary>
    /// Every tier has every feature: tiers differ in usage and limits. The one exception is Caxadia's paid badge, which
    /// says that somebody pays.
    /// </summary>
    [Fact]
    public void EveryTier_HasEveryFeature()
    {
        foreach (var (product, definition) in Example().Products)
            foreach (var (tier, options) in definition.Tiers)
                (options.Features ?? []).Should().BeEquivalentTo(
                    Products[product].Features.Where(f => f != "paid_badge" || tier != "free"),
                    "{0} {1} differs only in usage and limits", product, tier);
    }

    [Fact]
    public void Caxadia_Prices()
    {
        var example = Example();
        var caxadia = new ProductCatalog(example).Products["caxadia"];
        var meter = caxadia.Meters["caxadia.ai_tokens"];
        meter.Unit.Should().Be("token");
        meter.UnitPriceUsd.Should().Be(0.00000165m);
        caxadia.FreeEnabled.Should().BeTrue();

        var items = example.Billing!.Items;
        var prices = new Dictionary<string, decimal>
        {
            ["caxadia_pro_monthly"] = 20, ["caxadia_pro_yearly"] = 200,
            ["caxadia_team_monthly"] = 30, ["caxadia_team_yearly"] = 300
        };
        foreach (var (key, price) in prices)
        {
            items[key].Product.Should().Be("caxadia");
            items[key].UnitAmountUsd.Should().Be(price, "{0} is sold at the decided price", key);
            items[key].IncludedUsageUsd.Should().Be(key.EndsWith("_monthly", StringComparison.Ordinal) ? 10 : 120);
        }
    }

    [Fact]
    public void Ayrport_standalone_prices_match_the_other_products()
    {
        var items = Example().Billing!.Items;
        foreach (var tier in new[] { "pro", "team" })
        foreach (var interval in new[] { "monthly", "yearly" })
        {
            var price = items[$"ayrport_{tier}_{interval}"];
            price.UnitAmountUsd.Should().Be(items[$"chaox_{tier}_{interval}"].UnitAmountUsd);
            price.IncludedUsageUsd.Should().Be(0, "Ayrport has no Accounts usage meters");
        }
    }
}
