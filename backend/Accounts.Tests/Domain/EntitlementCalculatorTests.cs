using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Domain.Workspaces;
using FluentAssertions;

namespace Accounts.Tests.Domain;

public class EntitlementCalculatorTests
{
    internal static ProductCatalog Catalog(bool chaoxFree = true)
    {
        var options = Options(chaoxFree);
        foreach (var (id, product) in options.Products)
            foreach (var tier in product.Tiers.Values)
                foreach (var limit in OfferValidation.RequiredLimits(id, product))
                    tier.Limits!.TryAdd(limit, null);
        return new ProductCatalog(options);
    }

    private static CatalogOptions Options(bool chaoxFree) => new()
    {
        Tiers = new(StringComparer.OrdinalIgnoreCase)
        {
            ["free"] = new() { IncludedUsagePersonalUsd = 1m },
            ["pro"] = new() { IncludedUsagePerSeatUsd = 10m },
            ["team"] = new() { IncludedUsagePerSeatUsd = 10m },
            ["enterprise"] = new() { IncludedUsagePerSeatUsd = 20m }
        },
        Products = new(StringComparer.OrdinalIgnoreCase)
        {
            ["arxtic"] = new()
            {
                Tiers = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["free"] = new() { Features = [], Limits = new() { ["projects"] = 3, ["members"] = 5 } },
                    ["team"] = new() { Features = ["github"], Limits = new() { ["projects"] = null, ["members"] = null } }
                },
                Meters = new(StringComparer.OrdinalIgnoreCase) { ["arxtic.ai_tokens"] = new() { Unit = "token", UnitPriceUsd = 0.000002m } }
            },
            ["chaox"] = new()
            {
                FreeEnabled = chaoxFree,
                Tiers = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["free"] = new() { Features = [], Limits = new() { ["simulations"] = 5, ["members"] = 3 } },
                    ["team"] = new() { Features = ["plugins", "cloud"], Limits = new() { ["simulations"] = null, ["members"] = 25 } }
                }
            }
        }
    };

    [Fact]
    public void WithoutAPlan_EveryFreeEnabledProductIsFree()
    {
        var entitlements = EntitlementCalculator.Compute(Catalog(), WorkspaceKind.Team, billableMembers: 2, plan: null);

        entitlements.UsageTier.Should().Be("free");
        entitlements.Products.Keys.Should().Equal("arxtic", "chaox");
        entitlements.Products.Values.Should().OnlyContain(p => p.Tier == "free");
        entitlements.Caps.Should().Be(new MembershipCaps(3, null), "the smallest members limit applies");
        entitlements.IncludedUsageMicros.Should().Be(0, "Free included usage is for Personal workspaces only");
    }

    [Fact]
    public void FreeIncludedUsage_IsForPersonalWorkspacesOnly()
    {
        EntitlementCalculator.Compute(Catalog(), WorkspaceKind.Personal, 1, null).IncludedUsageMicros.Should().Be(1_000_000);
        EntitlementCalculator.Compute(Catalog(), WorkspaceKind.Team, 3, null).IncludedUsageMicros.Should().Be(0);
    }

    [Fact]
    public void FreeDisabled_LeavesTheProductOut()
    {
        var entitlements = EntitlementCalculator.Compute(Catalog(chaoxFree: false), WorkspaceKind.Team, 1, null);

        entitlements.Products.Keys.Should().Equal("arxtic");
        entitlements.Caps.MaxMembers.Should().Be(5);
    }

    [Fact]
    public void APlan_SetsTheTierOfItsProducts_SeatsAndIncludedUsage()
    {
        var plan = new WorkspacePlan("team", ["chaox"], seats: 4);

        var entitlements = EntitlementCalculator.Compute(Catalog(), WorkspaceKind.Team, billableMembers: 2, plan);

        entitlements.Products["chaox"].Tier.Should().Be("team");
        entitlements.Products["chaox"].Features.Should().Equal("cloud", "plugins");
        entitlements.Products["arxtic"].Tier.Should().Be("free");
        entitlements.Caps.Should().Be(new MembershipCaps(25, 4), "the paid product sets the cap, not Arxtic's Free limit");
        entitlements.IncludedUsageMicros.Should().Be(40_000_000, "10 USD per seat for 4 seats");
        entitlements.SpendLimitMicros.Should().BeNull();
    }

    [Fact]
    public void APlanFromBilling_SumsItsItemsIncludedUsage_PlusThePersonalAllowance()
    {
        var team = new WorkspacePlan("team", ["chaox", "arxtic"], seats: 3, includedUsageMicros: 75_000_000, spendLimitMicros: 5_000_000);
        var teamEntitlements = EntitlementCalculator.Compute(Catalog(), WorkspaceKind.Team, 3, team);
        teamEntitlements.IncludedUsageMicros.Should().Be(75_000_000);
        teamEntitlements.SpendLimitMicros.Should().Be(5_000_000);
        teamEntitlements.Caps.Should().Be(new MembershipCaps(25, 3), "Chaox Team's members limit; Arxtic Team has none");

        var pro = new WorkspacePlan("pro", ["chaox"], seats: null, includedUsageMicros: 10_000_000);
        EntitlementCalculator.Compute(Catalog(), WorkspaceKind.Personal, 1, pro).IncludedUsageMicros
            .Should().Be(11_000_000, "the Pro item's 10 USD plus Free's Personal 1 USD");
    }

    [Fact]
    public void Max_KeepsTheHigherValueOfEachDimension()
    {
        var before = new WorkspacePlan("team", ["chaox", "arxtic"], seats: 10, includedUsageMicros: 100);
        var after = new WorkspacePlan("team", ["chaox"], seats: 4, includedUsageMicros: 40, spendLimitMicros: 7);

        var max = WorkspacePlan.Max(after, before);

        max.ProductTiers.Keys.Should().BeEquivalentTo(["chaox", "arxtic"]);
        max.Seats.Should().Be(10);
        max.IncludedUsageMicros.Should().Be(100);
        max.SpendLimitMicros.Should().Be(7);
    }

    [Fact]
    public void Personal_AllowsOneMember() =>
        EntitlementCalculator.Compute(Catalog(), WorkspaceKind.Personal, 1, null).Caps.MaxMembers.Should().Be(1);

    [Fact]
    public void Catalog_RefusesBrokenConfiguration()
    {
        var options = new CatalogOptions();
        options.Tiers["free"] = new();
        options.Products["chaox"] = new() { Meters = new() { ["other.meter"] = new() { Unit = "x", UnitPriceUsd = -1 } } };

        var errors = CatalogOptionsValidator.Errors(options).ToList();

        errors.Should().Contain(e => e.Contains("Catalog:Tiers:pro is missing"));
        errors.Should().Contain(e => e.Contains("FreeEnabled but no free tier"));
        errors.Should().Contain(e => e.Contains("must be named chaox.<meter>"));
        errors.Should().Contain(e => e.Contains("UnitPriceUsd from 0 to 1000"));
    }
}
