using Accounts.Application.Common;
using Accounts.Application.Connectors;
using Microsoft.Extensions.Options;
using System.Net;
using Accounts.Api.Startup;
using Accounts.Application.Abstractions;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

public sealed class ProductDescriptorTests
{
    private const string Example = """
        {
          "Tiers": { "free": {}, "pro": {}, "team": {}, "enterprise": {} },
          "ProductDescriptors": {
            "atelier": {
              "schemaVersion": 1,
              "id": "atelier",
              "features": ["exhibit", "subscriber"],
              "servingFeature": "exhibit",
              "paidFeatures": ["subscriber"],
              "featureRequirements": { "subscriber": ["exhibit"] },
              "limits": ["members", "frames", "delay"],
              "limitRules": {
                "delay": { "unit": "seconds", "minimum": 2, "maximum": 60, "allowUnlimited": false, "lowerIsBetter": true },
                "frames": { "maximum": 100, "stackable": false },
                "members": { "allowAddOn": false }
              },
              "meters": ["atelier.print"],
              "meterUnits": { "atelier.print": "page" }
            }
          },
          "Products": {
            "hall": {
              "ProductId": "atelier", "ConnectorsEnabled": false,
              "Tiers": {
                "free": { "Limits": { "members": 1, "frames": 1, "delay": 60 } },
                "pro": { "Features": ["exhibit"], "Limits": { "members": 2, "frames": 20, "delay": 5 } },
                "enterprise": { "Features": ["exhibit", "subscriber"], "Limits": { "members": null, "frames": null, "delay": 2 } }
              },
              "Meters": { "hall.print": { "Unit": "page", "UnitPriceUsd": 0.05 } }
            }
          },
          "Billing": {
            "Items": {
              "hall_pro_monthly": { "Product": "hall", "Tier": "pro", "Interval": "monthly", "UnitAmountUsd": 9 }
            }
          }
        }
        """;

    private static CatalogOptions Read(string text = Example)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, text);
            var options = new CatalogOptions();
            CatalogFile.LoadInto(options, path);
            return options;
        }
        finally
        {
            File.Delete(path);
        }
    }

    private const string Works = """
        "marketplace": { "sellAt": "/studio/new", "items": [
          { "type": "print", "name": "Print", "page": "/prints/{id}/view", "taxCode": "txcd_10501000" }, { "type": "etching", "name": "Etching" }] },
        """;

    [Theory]
    [InlineData("", "", true)]
    [InlineData("/studio/new", "https://elsewhere.example", false)]
    [InlineData("/studio/new", "//elsewhere.example", false)]
    [InlineData("/prints/{id}/view", "/prints", false)]
    [InlineData("/prints/{id}/view", "/prints/{id}/{id}", false)]
    [InlineData("/prints/{id}/view", "//elsewhere.example/{id}", false)]
    [InlineData("/prints/{id}/view", "/prints?id={id}", false)]
    [InlineData("txcd_10501000", "10501000", false)]
    [InlineData("\"etching\"", "\"print\"", false)]
    [InlineData("\"etching\"", "\"An etching\"", false)]
    [InlineData("Etching", "", false)]
    public void What_people_sell_is_described_by_the_app(string from, string to, bool fine)
    {
        var works = from.Length == 0 ? Works : Works.Replace(from, to);
        var errors = CatalogOptionsValidator.Errors(Read(Example.Replace("\"features\": [", works + "\"features\": [")));
        if (fine) errors.Should().BeEmpty();
        else errors.Should().ContainSingle(error => error.Contains("atelier:marketplace"));
    }

    [Fact]
    public void The_page_of_a_work_has_the_id_at_the_end_of_its_resource()
    {
        var app = new Uri("https://hall.example.org/");
        var print = new MarketplaceItem("print", "Print", "/prints/{id}/view");
        print.PageOf("work-6f650196fd384410bbde0a277a426dc6", app).Should().Be("https://hall.example.org/prints/6f650196-fd38-4410-bbde-0a277a426dc6/view");
        print.PageOf("work-6f650196fd384410bbde0a277a426dcx", app).Should().BeNull();
        print.PageOf("6f650196fd384410bbde0a277a426dc6", app).Should().BeNull();
        print.PageOf("pass", app).Should().BeNull();
        (print with { Page = null }).PageOf("work-6f650196fd384410bbde0a277a426dc6", app).Should().BeNull();
    }

    [Fact]
    public void Connector_scopes_for_two_instances_are_explained_and_limited_by_current_role_and_features()
    {
        var options = Read(Example.Replace("\"ConnectorsEnabled\": false", "\"ConnectorsEnabled\": true")
            .Replace("\"id\": \"atelier\",", """
                "id": "atelier",
                "connectorScopes": [
                  {"scope": "atelier.read", "label": "Read frames", "viewers": true},
                  {"scope": "atelier.hang", "label": "Hang works", "feature": "exhibit"}
                ],
                """));
        options.Products["east"] = new CatalogProductOptions
        {
            ProductId = "atelier", ConnectorsEnabled = true,
            Tiers = options.Products["hall"].Tiers,
            Meters = new() { ["east.print"] = options.Products["hall"].Meters["hall.print"] }
        };
        CatalogOptionsValidator.Errors(options).Should().BeEmpty();
        var registry = new ConnectorRegistry(Options.Create(new ConnectorOptions { Enabled = true }),
            Options.Create(new AppOptions
            {
                ProductLinks = new()
                {
                    ["hall"] = new() { AppUrl = "https://hall.example.org" },
                    ["east"] = new() { AppUrl = "https://east.example.org" }
                }
            }), new ProductCatalog(options));
        registry.Product("https://hall.example.org/mcp").Should().Be("hall");
        registry.Product("https://east.example.org/mcp").Should().Be("east");
        registry.SupportedScopes.Should().BeEquivalentTo("atelier.read", "atelier.hang", "offline_access");
        var policy = registry.Permissions;
        var id = registry.ProductId("east");
        string[] requested = ["atelier.read", "atelier.hang"];
        policy.AreValid(id, requested).Should().BeTrue();
        policy.AreValid(id, ["atelier.read", "east.hang"]).Should().BeFalse();
        policy.AreValid(id, ["atelier.hang"]).Should().BeFalse();
        policy.Allowed(id, requested, new() { ["role"] = "viewer" }, new("exhibit")).Should().Equal("atelier.read");
        policy.Allowed(id, requested, new() { ["role"] = "member" }, new()).Should().Equal("atelier.read");
        policy.Allowed(id, requested, new() { ["role"] = "member" }, new("exhibit")).Should().Equal(requested);
        options.ProductDescriptors = new Dictionary<string, ProductDescriptor>
        {
            [id] = options.Descriptors[id] with
            {
                ConnectorScopes = [
                    new() { Scope = "atelier.read", Label = "Read frames", Feature = "exhibit" },
                    new() { Scope = "atelier.hang", Label = "Hang works", Viewers = true }
                ]
            }
        };
        var gated = new ConnectorPermissions(new ProductCatalog(options));
        gated.Allowed(id, requested, new() { ["role"] = "member" }, new()).Should().BeEmpty();
        gated.Allowed(id, requested, new() { ["role"] = "viewer" }, new("exhibit")).Should().BeEmpty();
        var guide = System.Text.Json.JsonSerializer.Serialize(policy.Guide(id));
        guide.Should().Contain("Hang works").And.NotContain("exhibit");
    }

    [Theory]
    [InlineData("other.read", "Read", "exhibit")]
    [InlineData("atelier.write", "Write", "exhibit")]
    [InlineData("atelier.read", " ", "exhibit")]
    [InlineData("atelier.read", "Read", "absent")]
    public void Invalid_permission_profiles_fail_closed(string scope, string label, string feature)
    {
        var options = Read();
        options.ProductDescriptors = new Dictionary<string, ProductDescriptor>
        {
            ["atelier"] = options.Descriptors["atelier"] with
            {
                ConnectorScopes = [new() { Scope = scope, Label = label, Feature = feature }]
            }
        };
        CatalogOptionsValidator.Errors(options).Should().Contain(e => e.Contains("connectorScopes"));
    }

    [Fact]
    public void Only_the_explicit_app_is_active_and_prices_stay_with_the_installation()
    {
        var options = Read();
        var catalog = new ProductCatalog(options);
        catalog.Products.Keys.Should().Equal("hall");
        catalog.Products["hall"].ServingFeature.Should().Be("exhibit");
        catalog.FindMeter("hall", "hall.print")!.UnitPriceUsd.Should().Be(0.05m);
        catalog.FindMeter("hall", "atelier.print").Should().BeNull();
        catalog.Billing.Items.Values.Single().UnitAmountMicros.Should().Be(9_000_000);
        WithoutBilling.LiftLimits(options);
        new ProductCatalog(options).Products["hall"].Tiers["free"].Features.Should().Equal("exhibit");
        options.ProductDescriptors = null;
        CatalogOptionsValidator.Errors(options).Should().Contain(e => e.Contains("supported ProductId"));
    }

    [Fact]
    public void Every_compatibility_descriptor_matches_the_example_and_has_an_identical_explicit_contract()
    {
        var options = new CatalogOptions();
        CatalogFile.LoadInto(options, AccountsApiFactory.CatalogPath);
        var compatibility = new ProductCatalog(options);
        options.Descriptors.Keys.Should().BeEquivalentTo(options.Products.Keys);
        options.ProductDescriptors = options.Descriptors;
        var explicitCatalog = new ProductCatalog(options);
        explicitCatalog.Products.Should().BeEquivalentTo(compatibility.Products);
        explicitCatalog.Billing.Items.Should().BeEquivalentTo(compatibility.Billing.Items);
        foreach (var (id, product) in explicitCatalog.Products)
        {
            var descriptor = options.Descriptors[id];
            descriptor.Limits.Should().BeEquivalentTo(product.Tiers.Values.First().Limits.Keys);
            descriptor.Features.Should().BeEquivalentTo(product.Tiers.Values.SelectMany(t => t.Features).Distinct());
            descriptor.Meters.Should().BeEquivalentTo(product.Meters.Keys);
            descriptor.MeterUnits.Should().BeEquivalentTo(product.Meters.ToDictionary(m => m.Key, m => m.Value.Unit));
        }
    }

    [Theory]
    [InlineData("\"schemaVersion\": 1", "\"schemaVersion\": 2")]
    [InlineData("\"schemaVersion\": 1", "\"schemaVersion\": \"1\"")]
    [InlineData("\"id\": \"atelier\"", "\"id\": \"wrong\"")]
    [InlineData("\"id\": \"atelier\"", "\"id\": \"atelier\", \"id\": \"atelier\"")]
    [InlineData("\"lowerIsBetter\"", "\"lowerIsBeter\"")]
    [InlineData("\"servingFeature\": \"exhibit\"", "\"servingFeature\": \"missing\"")]
    [InlineData("\"servingFeature\": \"exhibit\"", "\"servingFeature\": \"subscriber\"")]
    [InlineData("\"limits\": [\"members\"", "\"limits\": [\"frames\"")]
    [InlineData("\"minimum\": 2", "\"minimum\": 90")]
    [InlineData("\"delay\": 60", "\"delay\": null")]
    [InlineData("\"delay\": 60", "\"delay\": 61")]
    [InlineData("\"delay\": 60", "\"delay\": 1")]
    [InlineData("\"frames\": 20", "\"typo\": 20")]
    [InlineData("\"Features\": [\"exhibit\"]", "\"Features\": [\"undeclared\"]")]
    [InlineData("\"Features\": [\"exhibit\"]", "\"Features\": [\"subscriber\"]")]
    [InlineData("\"Unit\": \"page\"", "\"Unit\": \"job\"")]
    [InlineData("\"hall.print\"", "\"hall.other\"")]
    [InlineData("\"ProductId\": \"atelier\"", "\"ProductId\": \"ayrport\"")]
    public void Malformed_or_unregistered_contracts_cannot_start(string before, string after)
    {
        var options = Read(Example.Replace(before, after, StringComparison.Ordinal));
        FluentActions.Invoking(() => new ProductCatalog(options)).Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("administration")]
    [InlineData("administrator")]
    [InlineData("administration-api")]
    [InlineData("support")]
    [InlineData("support-api")]
    public void Administration_identifiers_are_reserved_for_both_products_and_instances(string id)
    {
        var options = Read(Example.Replace("atelier", id, StringComparison.Ordinal));
        CatalogOptionsValidator.Errors(options).Should().Contain(e => e.Contains("unreserved product ID"));
        options = Read(Example.Replace("hall", id, StringComparison.Ordinal));
        CatalogOptionsValidator.Errors(options).Should().Contain(e => e.Contains("unreserved instance ID"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_grant_for_unlimited_usage_cannot_be_issued_by_a_tier_or_required_limit(bool explicitRegistry)
    {
        var options = new CatalogOptions();
        CatalogFile.LoadInto(options, AccountsApiFactory.CatalogPath);
        if (explicitRegistry) options.ProductDescriptors = options.Descriptors;
        var product = options.Products.Values.First();
        product.RequiredLimits = ["usage"];
        foreach (var tier in product.Tiers.Values)
            tier.Limits!["usage"] = null;
        var errors = CatalogOptionsValidator.Errors(options);
        errors.Should().Contain(e => e.Contains("RequiredLimits: usage is reserved"));
        errors.Should().Contain(e => e.Contains("Limits: usage is reserved") && e.Contains(":Tiers:"));
    }

    [Fact]
    public void An_instance_cannot_shadow_another_product_or_use_unregistered_limits()
    {
        var options = Read();
        options.ProductDescriptors = new Dictionary<string, ProductDescriptor>(options.Descriptors)
        {
            ["hall"] = new() { Id = "hall", Features = [], Limits = ["members"], Meters = [] }
        };
        CatalogOptionsValidator.Errors(options).Should().Contain(e => e.Contains("unreserved instance ID"));
        options = Read();
        options.Products["hall"].Tiers["pro"].Limits!["undeclared"] = 1;
        CatalogOptionsValidator.Errors(options).Should().Contain(e => e.Contains("undeclared"));
    }

    [Fact]
    public void Direction_and_add_on_constraints_apply_to_the_instance_and_all_selected_add_ons()
    {
        var options = Read();
        var items = options.Billing!.Items;
        options.Products["hall"].Tiers["fast"] = new()
        {
            Features = ["exhibit"], Limits = new() { ["members"] = 2, ["frames"] = 20, ["delay"] = 2 }
        };
        foreach (var tier in new[] { "pro", "fast" })
        {
            items[tier] = new()
            {
                Product = "artists", Tier = tier, WorkspaceKind = "personal", PerSeat = false,
                Name = tier, Interval = "monthly", UnitAmountUsd = 15, Profiles = new() { ["hall"] = tier }
            };
        }
        foreach (var id in new[] { "extra", "more" })
            items[id] = new()
            {
                Product = id, Tier = "plus", WorkspaceKind = "personal", PerSeat = false,
                Name = id, Interval = "monthly", UnitAmountUsd = 5, CompatibleWith = ["pro"],
                LimitIncreases = new() { ["hall.frames"] = 10 }
            };
        var catalog = new ProductCatalog(options);
        PlanItem[] fast = [new("fast", 1)], slow = [new("pro", 1)];
        OfferSelection.Transition(fast, slow, catalog).Pending.Should().NotBeNull();
        OfferSelection.Transition(slow, fast, catalog).Immediate.Should().NotBeNull();
        PlanItem[] both = [new("pro", 1), new("extra", 1), new("more", 1)];
        OfferSelection.Resolve(both[..2], catalog).LimitIncreases!["hall.frames"].Should().Be(10);
        FluentActions.Invoking(() => OfferSelection.Resolve(both, catalog)).Should().Throw<DomainException>();
        options.Descriptors["atelier"].LimitRules["frames"] = new() { Maximum = 35 };
        var changed = new ProductCatalog(options);
        changed.Revision.Should().NotBe(catalog.Revision);
        FluentActions.Invoking(() => OfferSelection.Resolve(both, changed)).Should().Throw<DomainException>();
        foreach (var target in new[] { "hall.delay", "hall.members", "hall.frames" })
        {
            items["extra"].LimitIncreases = new() { [target] = target == "hall.frames" ? 16 : 1 };
            CatalogOptionsValidator.Errors(options).Should().Contain(e => e.Contains("Items:extra"));
        }
    }

    private static void Install(CatalogOptions options)
    {
        var instance = Read();
        options.ProductDescriptors = instance.ProductDescriptors;
        options.Products = instance.Products;
        options.Products["east"] = new() { ProductId = "atelier", Tiers = instance.Products["hall"].Tiers, ConnectorsEnabled = false };
        options.Billing = instance.Billing;
    }

    private static async Task<bool> CanServe(HttpClient client, string instance, string workspace) =>
        (await client.PostJsonAsync("/v1/entitlements/availability",
            new { product = instance, workspaceIds = new[] { workspace } }, HttpStatusCode.OK))[0]
            .GetProperty("canServe").GetBoolean();

    [Fact]
    public void A_registry_without_aliases_still_scopes_payment_and_retention_dates_to_the_product()
    {
        var options = Read(Example.Replace("atelier", "hall", StringComparison.Ordinal));
        options.Products["hall"].ProductId = null;
        options.Products["hall"].ConnectorsEnabled = true;
        options.ProductDescriptors = new Dictionary<string, ProductDescriptor>(options.Descriptors)
        {
            ["east"] = new() { Id = "east", Features = ["show"], ServingFeature = "show", Limits = ["members"], Meters = [] }
        };
        options.Products["east"] = new() { FreeEnabled = false };
        var catalog = new ProductCatalog(options);
        catalog.HasInstanceBindings.Should().BeFalse();
        var billing = WorkspaceBilling.Create("ws_artist");
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = now.AddMonths(1);
        billing.ApplySubscription(new("sub", "cus", SubscriptionStatus.Active, BillingInterval.Monthly,
            [new PlanItem("hall_pro_monthly", 1)], null, now, end, false), now, TimeSpan.Zero);
        billing.MarkPaidThrough(end);
        var at = end.AddDays(1);
        ServingEntitlementService.Decide(catalog, true, "hall", billing, null, at).PaidThrough.Should().Be(end);
        var other = ServingEntitlementService.Decide(catalog, true, "east", billing, null, at);
        other.PaidThrough.Should().BeNull();
        other.EndedAt.Should().BeNull();
        other.CanServe.Should().BeFalse();
    }

    [Fact]
    public async Task Serving_and_loss_events_follow_the_descriptor_and_are_isolated_per_instance()
    {
        await using var setup = BillingSetup.Create(new() { ["Operator:Subjects:0"] = "sub-operator" }, extension: Install);
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        using var hall = setup.Factory.ClientFor(TestTokens.Service("hall-service"));
        using var east = setup.Factory.ClientFor(TestTokens.Service("east-service"));
        object Request(string capability) => new { product = "hall", workspaceId = workspace, accountSub = owner.Sub, capability };
        await hall.PostJsonAsync("/v1/entitlements/resolve", Request("publish_games"), HttpStatusCode.BadRequest);
        await hall.PostJsonAsync("/v1/entitlements/resolve", Request("exhibit"), HttpStatusCode.OK);
        await east.PostJsonAsync("/v1/entitlements/resolve", Request("exhibit"), HttpStatusCode.Forbidden);

        var subscription = await setup.SubscribeAsync(owner, workspace, "hall", "pro");
        (await CanServe(hall, "hall", workspace)).Should().BeTrue();
        (await CanServe(east, "east", workspace)).Should().BeFalse();
        var deadlines = await setup.Factory.WithScopeAsync(s =>
            s.GetRequiredService<IAccountsDbContext>().ServingDeadlines.ToListAsync());
        deadlines.Should().ContainSingle().Which.InstanceId.Should().Be("hall");

        var admin = new TestUser(setup.Factory, "Operator");
        var expires = setup.Factory.Time.GetUtcNow().AddHours(2);
        await admin.Client.PostJsonAsync("/api/operator/grants", new
        {
            requestId = Guid.NewGuid(), action = "grant", product = "east", workspaceId = workspace,
            profile = "enterprise", reason = "Temporary exhibition", expiresAt = expires
        }, HttpStatusCode.OK);
        (await CanServe(east, "east", workspace)).Should().BeTrue();
        setup.Factory.Time.Advance(TimeSpan.FromHours(3));
        const string events = "/v1/entitlements/events";
        (await east.GetJsonAsync(events)).GetProperty("events")[0].GetProperty("effectiveAt").GetDateTimeOffset().Should().Be(expires);
        (await hall.GetJsonAsync(events)).GetProperty("events").GetArrayLength().Should().Be(0);
        await owner.Client.PostJsonAsync($"/api/workspaces/{workspace}/billing/cancel", null, HttpStatusCode.OK);
        setup.Factory.Time.Advance(new DateTimeOffset(subscription.PeriodEnd) - setup.Factory.Time.GetUtcNow());
        for (var i = 0; i < 2; i++)
        {
            var losses = (await hall.GetJsonAsync(events)).GetProperty("events");
            losses.GetArrayLength().Should().Be(1);
            losses[0].Str("product").Should().Be("hall");
            losses[0].GetProperty("effectiveAt").GetDateTimeOffset().Should().Be(new DateTimeOffset(subscription.PeriodEnd));
        }
    }
}
