using System.Net;
using Accounts.Api.Startup;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using Accounts.Tests.TestSupport;
using FluentAssertions;

namespace Accounts.Tests.Api;

public class CustomOfferTests
{
    private static void Extend(CatalogOptions options)
    {
        options.Products["ayrport"].Tiers["studio"] = new()
        {
            Name = "Studio", Version = 3, Features = ["publish_games"],
            Limits = new()
            {
                ["games"] = 40, ["published_games"] = 40, ["upload_bytes_mb"] = 256,
                ["retained_bytes_mb"] = 5120, ["monthly_delivery_mb"] = null, ["members"] = null
            }
        };
        options.Products["caxadia"].Tiers["writer"] = new()
        {
            Features = ["long_form"],
            Limits = new() { ["members"] = null, ["spaces"] = 10, ["storage_mb"] = null, ["monthly_delivery_mb"] = null }
        };
        options.Billing!.Items["creator_duo_v1"] = new()
        {
            Product = "creator-duo", Name = "Creator Duo", Version = 1, Tier = "creative",
            WorkspaceKind = "team", PerSeat = true, UnitAmountUsd = 30, IncludedUsageUsd = 4,
            Interval = "monthly", Profiles = new() { ["ayrport"] = "studio", ["caxadia"] = "writer" }
        };
        options.Billing.Items["extra_games_v1"] = new()
        {
            Product = "extra-games", Name = "Extra games", Tier = "extra",
            WorkspaceKind = "team", PerSeat = false, UnitAmountUsd = 5, Interval = "monthly",
            CompatibleWith = ["creator_duo_v1"], LimitIncreases = new() { ["ayrport.games"] = 10 }
        };
    }

    private static CatalogOptions Options()
    {
        var options = new CatalogOptions
        {
            Tiers = Tiers.All.ToDictionary(tier => tier, _ => new CatalogTierOptions()),
            Products = new()
            {
                ["ayrport"] = new() { FreeEnabled = false, RequiredLimits = ["games"] },
                ["caxadia"] = new() { FreeEnabled = false }
            },
            Billing = new()
        };
        Extend(options);
        return options;
    }

    [Theory]
    [InlineData("arxtic", "guests")]
    [InlineData("arxtic", "storage_mb")]
    [InlineData("arxtic", "monthly_delivery_mb")]
    [InlineData("biostox", "members")]
    [InlineData("caxadia", "members")]
    [InlineData("caxadia", "storage_mb")]
    [InlineData("caxadia", "monthly_delivery_mb")]
    [InlineData("chaox", "run_retention_days")]
    [InlineData("chaox", "storage_mb")]
    [InlineData("chaox", "monthly_delivery_mb")]
    [InlineData("ayrport", "monthly_delivery_mb")]
    [InlineData("xygnal", "sources")]
    public void Every_tier_names_every_limit_of_its_product(string id, string limit)
    {
        var options = new CatalogOptions();
        CatalogFile.LoadInto(options, AccountsApiFactory.CatalogPath);
        var product = options.Products[id];
        product.RequiredLimits = [];
        var team = product.Tiers["team"];
        team.Limits!.Remove(limit).Should().BeTrue();
        CatalogOptionsValidator.Errors(options).Should().Contain(e => e.Contains("missing " + limit));
        team.Limits[limit] = null;
        CatalogOptionsValidator.Errors(options).Should().BeEmpty("null explicitly means unlimited");
    }

    [Fact]
    public void Bundles_grant_only_listed_profiles_and_count_seats_and_allowance_once()
    {
        var options = Options();
        options.ProductDescriptors = new Dictionary<string, ProductDescriptor>(options.Descriptors)
        {
            ["new-product"] = new() { Id = "new-product", Features = [], Limits = ["members"], Meters = [] }
        };
        options.Products["new-product"] = new() { FreeEnabled = false };
        var catalog = new ProductCatalog(options);
        var lines = OfferSelection.Select(["creator_duo_v1", "extra_games_v1"], catalog, WorkspaceKind.Team, 3, catalog.Revision);
        lines.Should().Equal(new PlanItem("creator_duo_v1", 3), new PlanItem("extra_games_v1", 1));
        var plan = PlanCalculator.FromItems(lines, catalog);
        var grants = EntitlementCalculator.Compute(catalog, WorkspaceKind.Team, 2, plan);
        grants.Products.Keys.Should().BeEquivalentTo(["ayrport", "caxadia"]);
        grants.Products["ayrport"].Tier.Should().Be("studio");
        grants.Products["ayrport"].Limits["games"].Should().Be(50);
        grants.Products["caxadia"].Tier.Should().Be("writer");
        grants.IncludedUsageMicros.Should().Be(12_000_000);
        plan!.Seats.Should().Be(3);
        var alone = lines.Take(1).ToArray();
        OfferSelection.Transition(alone, lines, catalog).Immediate.Should().NotBeNull();
        OfferSelection.Transition(lines, alone, catalog).Pending.Should().NotBeNull();
    }

    [Fact]
    public void A_retired_price_keeps_its_grants_but_cannot_start_a_new_subscription()
    {
        var options = Options();
        options.Billing!.Items["creator_duo_v1"].Retired = true;
        var catalog = new ProductCatalog(options);
        catalog.Billing.LookupKeys.Should().NotContain("creator_duo_v1");
        PlanCalculator.FromItems([new("creator_duo_v1", 2)], catalog)!.ProductTiers["ayrport"].Should().Be("studio");
        FluentActions.Invoking(() => OfferSelection.Select(["creator_duo_v1"], catalog, WorkspaceKind.Team, 2, catalog.Revision))
            .Should().Throw<DomainException>();
    }

    [Fact]
    public void Incomplete_caps_unknown_profiles_and_incompatible_addons_fail_validation()
    {
        var options = Options();
        options.Products["ayrport"].Tiers["studio"].Limits!.Clear();
        options.Billing!.Items["creator_duo_v1"].Profiles["caxadia"] = "unknown";
        options.Billing.Items["extra_games_v1"].Interval = "yearly";
        var errors = CatalogOptionsValidator.Errors(options).ToList();
        errors.Should().Contain(e => e.Contains("missing games"));
        errors.Should().Contain(e => e.Contains("unknown product profile"));
        errors.Should().Contain(e => e.Contains("incompatible base offer"));
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData(5, 60)]
    public void A_longer_Arxtic_interval_is_a_reduction_and_cannot_be_an_add_on(int? faster, int slower)
    {
        var options = Options();
        var items = options.Billing!.Items;
        options.Products["arxtic"] = new() { FreeEnabled = false };
        foreach (var (name, minutes) in new[] { ("frequent", faster), ("occasional", (int?)slower) })
        {
            options.Products["arxtic"].Tiers[name] = new()
            {
                Limits = new()
                {
                    ["projects"] = 5, ["guests"] = null, ["members"] = null, ["live_sections"] = null,
                    ["storage_mb"] = 1000, ["monthly_delivery_mb"] = null, ["min_check_interval"] = minutes
                }
            };
            items[name] = new()
            {
                Product = "monitors", Name = name, Tier = name, Profiles = new() { ["arxtic"] = name },
                WorkspaceKind = "team", PerSeat = false, Interval = "monthly", UnitAmountUsd = 25
            };
        }
        var catalog = new ProductCatalog(options);
        PlanItem[] fast = [new("frequent", 1)], slow = [new("occasional", 1)];
        OfferSelection.Transition(fast, slow, catalog).Pending.Should().NotBeNull();
        OfferSelection.Transition(slow, fast, catalog).Immediate.Should().NotBeNull();
        items["extra_games_v1"].CompatibleWith = ["occasional"];
        items["extra_games_v1"].LimitIncreases = new() { ["arxtic.min_check_interval"] = 1 };
        CatalogOptionsValidator.Errors(options).Should().Contain(e => e.Contains("longer source intervals"));
    }

    [Fact]
    public void Faster_xygnal_polling_expands_immediately_and_a_slowdown_waits_for_renewal()
    {
        var options = Options();
        var items = options.Billing!.Items;
        options.Products["xygnal"] = new() { FreeEnabled = false };
        foreach (var (name, hours) in new[] { ("hourly", 1), ("daily", 24) })
        {
            options.Products["xygnal"].Tiers[name] = new()
            {
                Limits = new()
                {
                    ["products"] = 1, ["sources"] = 5, ["contacts"] = 25, ["events"] = 100,
                    ["messages"] = 20, ["source_interval_hours"] = hours, ["members"] = null
                }
            };
            items[name] = new()
            {
                Product = "research", Name = name, Tier = name, Profiles = new() { ["xygnal"] = name },
                WorkspaceKind = "personal", PerSeat = false, Interval = "monthly", UnitAmountUsd = 25
            };
        }
        var catalog = new ProductCatalog(options);
        PlanItem[] hourly = [new("hourly", 1)], daily = [new("daily", 1)];
        OfferSelection.Transition(hourly, daily, catalog).Pending.Should().NotBeNull();
        OfferSelection.Transition(daily, hourly, catalog).Immediate.Should().NotBeNull();

        items["extra_games_v1"].CompatibleWith = ["daily"];
        items["extra_games_v1"].WorkspaceKind = "personal";
        items["extra_games_v1"].LimitIncreases = new() { ["xygnal.source_interval_hours"] = 1 };
        var limits = options.Products["xygnal"].Tiers["hourly"].Limits!;
        limits["source_interval_hours"] = null;
        limits.Remove("contacts");
        var errors = CatalogOptionsValidator.Errors(options).ToList();
        errors.Should().Contain(e => e.Contains("longer source intervals"));
        errors.Should().Contain(e => e.Contains("from 1 to 720"));
        errors.Should().Contain(e => e.Contains("missing contacts"));
    }

    [Fact]
    public async Task Flat_team_checkout_checks_all_members_even_when_viewers_do_not_take_seats()
    {
        await using var s = BillingSetup.Create(extension: options =>
        {
            Extend(options);
            options.Billing!.Items["creator_duo_v1"].PerSeat = false;
            options.Products["ayrport"].Tiers["studio"].Limits!["members"] = 1;
            foreach (var product in options.Products.Values)
                product.Tiers["free"].Limits!["members"] = 4;
        });
        var user = new TestUser(s.Factory, "Owner");
        var workspace = (await user.CreateTeamAsync("Creators")).Str("id");
        await user.AddMemberAsync(workspace, new TestUser(s.Factory, "Reader"), "viewer");
        var revision = (await user.Client.GetJsonAsync("/api/billing/pricing")).Str("catalogRevision");
        var problem = await user.Client.PostJsonAsync($"/api/workspaces/{workspace}/billing/checkout",
            new { lookupKey = "creator_duo_v1", catalogRevision = revision }, HttpStatusCode.Conflict);
        problem.Code().Should().Be("members-over-limit");
        s.Stripe.SubscriptionCheckouts.Should().BeEmpty();
    }

    [Fact]
    public async Task Checkout_and_confirmed_changes_reject_overlaps_and_stale_revisions()
    {
        await using var s = BillingSetup.Create(extension: Extend);
        var user = new TestUser(s.Factory, "Owner");
        var workspace = (await user.CreateTeamAsync("Creators")).Str("id");
        var pricing = await user.Client.GetJsonAsync("/api/billing/pricing");
        var revision = pricing.Str("catalogRevision");
        var card = pricing.GetProperty("plans").EnumerateArray().Single(p => p.Str("lookupKey") == "creator_duo_v1");
        card.Str("workspaceKind").Should().Be("team");
        card.GetProperty("profiles").Str("ayrport").Should().Be("studio");
        var url = $"/api/workspaces/{workspace}/billing";
        await user.Client.PostJsonAsync(url + "/checkout",
            new { lookupKey = "creator_duo_v1", catalogRevision = "stale" }, HttpStatusCode.Conflict);
        await user.Client.PostJsonAsync(url + "/checkout",
            new { lookupKey = "extra_games_v1", catalogRevision = revision }, HttpStatusCode.BadRequest);
        s.Stripe.SubscriptionCheckouts.Should().BeEmpty();

        var opened = await user.Client.PostJsonAsync(url + "/checkout",
            new { lookupKey = "creator_duo_v1", seats = 2, catalogRevision = revision }, HttpStatusCode.OK);
        s.Stripe.SubscriptionCheckouts.Values.Single().Lines.Should().Equal(new CheckoutLine("price_creator_duo_v1", 2));
        var id = FakeStripe.SessionIdFrom(opened.Str("url"));
        s.Stripe.CompleteSubscriptionCheckout(id);
        (await s.SendEventAsync("checkout.session.completed", new { id, @object = "checkout.session", client_reference_id = workspace }))
            .Should().Be("applied");
        var entitlements = await user.Client.GetJsonAsync($"/api/workspaces/{workspace}/entitlements");
        BillingSetup.TierOf(entitlements, "ayrport").Should().Be("studio");
        BillingSetup.TierOf(entitlements, "caxadia").Should().Be("writer");
        entitlements.Str("includedUsageUsd").Should().Be("8.000000");
        await user.Client.PostJsonAsync(url + "/changes/preview",
            new { lookupKeys = new[] { "creator_duo_v1", "ayrport_team_monthly" }, catalogRevision = revision }, HttpStatusCode.BadRequest);
        var keys = new[] { "creator_duo_v1", "extra_games_v1" };
        var preview = await user.Client.PostJsonAsync(url + "/changes/preview",
            new { lookupKeys = keys, catalogRevision = revision }, HttpStatusCode.OK);
        preview.Str("when").Should().Be("now");
        await user.Client.PostJsonAsync(url + "/changes",
            new { lookupKeys = keys, catalogRevision = revision, previewRevision = preview.Str("previewRevision") }, HttpStatusCode.OK);
        s.Stripe.Updates.Should().ContainSingle();
    }
}
