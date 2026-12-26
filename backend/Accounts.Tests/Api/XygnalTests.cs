using System.Net;
using System.Text.Json;
using Accounts.Tests.TestSupport;
using FluentAssertions;

namespace Accounts.Tests.Api;

/// <summary>Xygnal's plans and its two paid meters, from the shipped catalog.</summary>
public class XygnalTests
{
    [Fact]
    public async Task A_product_without_prices_of_its_own_comes_with_Free_and_All_Apps()
    {
        await using var s = BillingSetup.Create(extension: catalog =>
        {
            foreach (var item in catalog.Billing!.Items.Where(i => i.Value.Product == "xygnal").Select(i => i.Key).ToList())
                catalog.Billing.Items.Remove(item);
        });
        var owner = new TestUser(s.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var api = $"/api/workspaces/{workspace}/entitlements";
        BillingSetup.Products(await owner.Client.GetJsonAsync(api)).EnumerateArray()
            .Single(p => p.Str("product") == "xygnal").Str("tier").Should().Be("free");
        await s.SubscribeAsync(owner, workspace, "all-apps", "pro", "monthly", null);
        BillingSetup.Products(await owner.Client.GetJsonAsync(api)).EnumerateArray()
            .Should().HaveCount(6).And.OnlyContain(p => p.Str("tier") == "pro");
    }

    [Theory]
    [InlineData("xygnal", "pro", "monthly", 50, 3)]
    [InlineData("xygnal", "team", "yearly", 200, 1)]
    [InlineData("all-apps", "pro", "monthly", 50, 3)]
    [InlineData("all-apps", "team", "yearly", 200, 1)]
    public async Task Plans_grant_their_limits_and_leave_usage_to_the_workspaces_pool(
        string product, string tier, string interval, int products, int hours)
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = tier == "team";
        var workspace = team ? (await owner.CreateTeamAsync("Studio")).Str("id")
            : (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var api = $"/api/workspaces/{workspace}/entitlements";
        var free = BillingSetup.Products(await owner.Client.GetJsonAsync(api)).EnumerateArray().Single(p => p.Str("product") == "xygnal");
        free.Str("tier").Should().Be("free");
        Limits(free, 5, 12);
        await s.SubscribeAsync(owner, workspace, product, tier, interval, team ? 2 : null);
        var paid = BillingSetup.Products(await owner.Client.GetJsonAsync(api)).EnumerateArray().Single(p => p.Str("product") == "xygnal");
        paid.Str("tier").Should().Be(tier);
        paid.GetProperty("features").EnumerateArray().Select(f => f.GetString()).Should().Contain("agents");
        Limits(paid, products, hours);

        static void Limits(JsonElement entitlement, int products, int hours)
        {
            var limits = entitlement.GetProperty("limits");
            limits.GetProperty("products").GetInt32().Should().Be(products);
            limits.GetProperty("source_interval_hours").GetInt32().Should().Be(hours);
        }
    }

    [Fact]
    public async Task Only_its_own_service_reports_its_meters()
    {
        await using var setup = BillingSetup.Create();
        var owner = new TestUser(setup.Factory, "Owner");
        var workspaceId = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var own = setup.Factory.ClientFor(TestTokens.Service("xygnal-service"));
        var other = setup.Factory.ClientFor(TestTokens.Service("chaox-service"));
        foreach (var meter in new[] { "xygnal.ai_tokens", "xygnal.grounding_queries" })
        {
            var request = new { workspaceId, product = "xygnal", accountSub = owner.Sub, meter, quantity = 1, idempotencyKey = meter };
            await other.PostJsonAsync("/v1/usage/reservations", request, HttpStatusCode.Forbidden);
            await own.PostJsonAsync("/v1/usage/reservations", request, HttpStatusCode.Created);
        }
    }
}
