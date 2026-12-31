using System.Net;
using System.Text.Json;
using Accounts.Tests.TestSupport;
using FluentAssertions;

namespace Accounts.Tests.Api;

/// <summary>
/// Ayrport's Free tier publishes, from a Personal workspace and from a Team: the answer has no end date, and the end of
/// a paid or granted right stays a loss even though Free takes over.
/// </summary>
public sealed class FreePublishingTests
{
    private static HttpClient Ayrport(AccountsApiFactory factory) =>
        factory.ClientFor(TestTokens.Service("ayrport-service"));

    private static async Task<JsonElement> StatusAsync(HttpClient service, string workspace) =>
        (await service.PostJsonAsync("/v1/entitlements/availability",
            new { product = "ayrport", workspaceIds = new[] { workspace } }, HttpStatusCode.OK))[0];

    private static async Task<int> LossesAsync(HttpClient service) =>
        (await service.GetJsonAsync("/v1/entitlements/events?after=0")).GetProperty("events").GetArrayLength();

    private static async Task<string> PersonalAsync(TestUser user) =>
        (await user.MeAsync()).GetProperty("workspaces")[0].Str("id");

    private static void ShouldServeOnFree(JsonElement status)
    {
        status.GetProperty("canServe").GetBoolean().Should().BeTrue();
        status.GetProperty("permanent").GetBoolean().Should().BeTrue();
        status.Str("grantSource").Should().Be("free");
        foreach (var date in new[] { "paidThrough", "validUntil", "endedAt" })
            status.GetProperty(date).ValueKind.Should().Be(JsonValueKind.Null, date);
        status.GetProperty("limits").GetProperty("published_games").GetInt32().Should().Be(100);
    }

    [Fact]
    public async Task A_free_workspace_serves_without_an_end_and_so_does_a_free_team()
    {
        await using var setup = BillingSetup.Create();
        var owner = new TestUser(setup.Factory, "Owner");
        var personal = await PersonalAsync(owner);
        var team = (await owner.CreateTeamAsync("Studio", "studio")).Str("id");
        var service = Ayrport(setup.Factory);

        // Check the wire format and all of the example catalog’s Free limits.
        var free = await StatusAsync(service, personal);
        var revision = free.GetProperty("revision").GetInt64();
        free.GetRawText().Should().Be(
            $$"""{"workspaceId":"{{personal}}","workspaceState":"active","canServe":true,"paidThrough":null,"validUntil":null,"permanent":true,"limits":{"games":100,"members":5,"monthly_delivery_mb":5120,"published_games":100,"retained_bytes_mb":5120,"upload_bytes_mb":256},"endedAt":null,"grantSource":"free","revision":{{revision}}}""");
        var workspaces = await service.PostJsonAsync("/v1/entitlements/workspaces",
            new { product = "ayrport", accountSub = owner.Sub }, HttpStatusCode.OK);
        workspaces[0].GetRawText().Should().Be(
            $$"""{"workspaceId":"{{personal}}","slug":"{{workspaces[0].Str("slug")}}","name":"{{workspaces[0].Str("name")}}","kind":"personal","role":"owner","canPublish":true,"paidThrough":null}""");
        workspaces[1].GetProperty("canPublish").GetBoolean().Should().BeTrue();
        ShouldServeOnFree(await StatusAsync(service, team));

        (await LossesAsync(service)).Should().Be(0);
        async Task<string[]> FeaturesAsync(string workspace) =>
            (await owner.Client.GetJsonAsync($"/api/workspaces/{workspace}/entitlements")).GetProperty("products")
                .EnumerateArray().Single(p => p.Str("product") == "ayrport").GetProperty("features")
                .EnumerateArray().Select(f => f.GetString()!).ToArray();
        (await FeaturesAsync(personal)).Should().Equal("ai", "publish_games");
        (await FeaturesAsync(team)).Should().Equal("ai", "publish_games");
    }

    [Fact]
    public async Task A_paid_plan_that_ends_is_one_loss_and_Free_takes_over()
    {
        await using var setup = BillingSetup.Create();
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = await PersonalAsync(owner);
        var service = Ayrport(setup.Factory);
        var subscription = await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        var paid = await StatusAsync(service, workspace);
        paid.Str("grantSource").Should().Be("subscription");
        paid.GetProperty("limits").GetProperty("games").GetInt32().Should().Be(2000);
        (await LossesAsync(service)).Should().Be(0, "buying a plan isn't a loss of Free's right");

        // The renewal is late: Free keeps the titles up and nothing is lost yet.
        setup.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(1));
        ShouldServeOnFree(await StatusAsync(service, workspace));
        (await LossesAsync(service)).Should().Be(0);

        subscription.Status = "canceled";
        await setup.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(subscription));
        (await LossesAsync(service)).Should().Be(1);
        ShouldServeOnFree(await StatusAsync(service, workspace));
        (await LossesAsync(service)).Should().Be(1);
    }

    [Fact]
    public async Task An_operator_can_suspend_Free_publishing_and_a_withdrawn_grant_is_a_loss()
    {
        await using var setup = BillingSetup.Create(new() { ["Operator:Subjects:0"] = "sub-operator" });
        var owner = new TestUser(setup.Factory, "Owner");
        var admin = new TestUser(setup.Factory, "Operator");
        var workspace = await PersonalAsync(owner);
        var service = Ayrport(setup.Factory);
        async Task DecideAsync(string action, string? profile = null)
        {
            await admin.Client.PostJsonAsync("/api/operator/grants",
                new { requestId = Guid.NewGuid(), action, product = "ayrport", workspaceId = workspace, profile, reason = "Test" },
                HttpStatusCode.OK);
            setup.Factory.Time.Advance(TimeSpan.FromSeconds(1));
        }

        await DecideAsync("suspend");
        var held = await StatusAsync(service, workspace);
        held.GetProperty("canServe").GetBoolean().Should().BeFalse();
        held.Str("workspaceState").Should().Be("suspended");
        (await LossesAsync(service)).Should().Be(1);
        await DecideAsync("resume");
        ShouldServeOnFree(await StatusAsync(service, workspace));

        await DecideAsync("grant", "pro");
        (await StatusAsync(service, workspace)).Str("grantSource").Should().Be("manual");
        await DecideAsync("revoke");
        ShouldServeOnFree(await StatusAsync(service, workspace));
        (await LossesAsync(service)).Should().Be(2, "titles above Free's limits go offline with the grant");
    }
}
