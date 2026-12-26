using System.Net;
using System.Text.Json;
using Accounts.Tests.TestSupport;
using FluentAssertions;

namespace Accounts.Tests.Api;

/// <summary>
/// An installation that sells nothing (<c>Billing:Provider=none</c>, the default) gives every workspace the Enterprise
/// limits on Free. <c>Billing:FreeLimits</c> keeps Free as the catalog has it.
/// </summary>
public sealed class WithoutBillingTests
{
    private static AccountsApiFactory Create(bool freeLimits = false) =>
        new(new Dictionary<string, string?> { ["Billing:FreeLimits"] = freeLimits ? "true" : "false" });

    private static async Task<JsonElement> ProductAsync(TestUser user, string workspace, string product) =>
        (await user.Client.GetJsonAsync($"/api/workspaces/{workspace}/entitlements")).GetProperty("products")
            .EnumerateArray().Single(p => p.Str("product") == product);

    private static string?[] Features(JsonElement product) =>
        product.GetProperty("features").EnumerateArray().Select(f => f.GetString()).ToArray();

    [Fact]
    public async Task Every_workspace_has_Enterprise_limits_and_features_except_the_paid_badge()
    {
        await using var factory = Create();
        var owner = new TestUser(factory, "Owner");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var team = (await owner.CreateTeamAsync("Team")).Str("id");
        foreach (var workspace in new[] { personal, team })
        {
            var caxadia = await ProductAsync(owner, workspace, "caxadia");
            caxadia.Str("tier").Should().Be("free");
            Features(caxadia).Should().Equal("agent_members", "ai", "long_form", "team_publishing");
            foreach (var product in new[] { "arxtic", "ayrport", "biostox", "caxadia", "chaox", "xygnal" })
            {
                var limits = (await ProductAsync(owner, workspace, product)).GetProperty("limits");
                (string Name, int Value)[] expected = product switch
                {
                    "ayrport" => [("upload_bytes_mb", 256)],
                    "chaox" => [("concurrent_cloud_runs", 16)],
                    "xygnal" => [("source_interval_hours", 1)],
                    _ => []
                };
                limits.EnumerateObject().Where(l => l.Value.ValueKind != JsonValueKind.Null)
                    .Select(l => (l.Name, l.Value.GetInt32())).Should().BeEquivalentTo(expected, product);
            }
        }

        // Members and Teams have no limit either.
        for (var i = 0; i < 5; i++)
            await owner.AddMemberAsync(team, new TestUser(factory, $"Member{i}"));
        for (var i = 0; i < 4; i++)
            await owner.CreateTeamAsync($"Team {i}");
    }

    [Fact]
    public async Task Usage_is_recorded_without_an_end()
    {
        await using var factory = Create();
        var owner = new TestUser(factory, "Owner");
        var team = (await owner.CreateTeamAsync("Team")).Str("id");
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));
        for (var i = 0; i < 3; i++)
        {
            var hold = await chaox.PostJsonAsync("/v1/usage/reservations", new
            {
                workspaceId = team, product = "chaox", accountSub = owner.Sub, meter = "cloud_cpu_seconds",
                quantity = 1_000_000_000, idempotencyKey = $"run-{i}"
            }, HttpStatusCode.Created);
            await chaox.PostJsonAsync($"/v1/usage/reservations/{hold.Str("reservationId")}/commit", new { quantity = 1_000_000_000 },
                HttpStatusCode.OK);
        }

        var pool = (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/usage")).GetProperty("pool");
        pool.GetProperty("unlimited").GetBoolean().Should().BeTrue();
        pool.GetProperty("membersOwn").GetBoolean().Should().BeFalse();
        pool.Str("includedUsedUsd").Should().Be("150000.000000");
    }

    [Fact]
    public async Task FreeLimits_keeps_what_the_catalog_gives_Free()
    {
        await using var factory = Create(freeLimits: true);
        var owner = new TestUser(factory, "Owner");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var limits = (await ProductAsync(owner, personal, "chaox")).GetProperty("limits");
        limits.GetProperty("simulations").GetInt32().Should().Be(50);
        limits.GetProperty("concurrent_cloud_runs").GetInt32().Should().Be(4);
        (await owner.Client.GetJsonAsync($"/api/workspaces/{personal}/usage")).GetProperty("pool")
            .GetProperty("unlimited").GetBoolean().Should().BeFalse();
    }
}
