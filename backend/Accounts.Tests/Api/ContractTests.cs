using System.Net;
using System.Text.Json;
using Accounts.Application.ClaimSync;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

/// <summary>The API for the apps answers what the apps' client expects: every example of the shared packages, played once.</summary>
public sealed class ContractTests
{
    private static AccountsApiFactory Factory() => new(
        new Dictionary<string, string?>
        {
            ["Operator:Subjects:0"] = "sub-mod", ["App:ProductLinks:caxadia:AppUrl"] = "https://app.example.org",
            ["BugReports:Email"] = "bugs@example.org"
        },
        AccountsApiFactory.Catalog(catalog =>
        {
            foreach (var tier in new[] { "free", "pro" }.Select(tier => catalog.Products["caxadia"].Tiers[tier]))
            {
                tier.Features!.Add("agent_members");
                tier.Limits!["spaces"] = null;
            }
        }));

    [Fact]
    public async Task Every_call_of_the_apps_gets_the_answer_of_its_example()
    {
        await using var factory = Factory();
        var (ada, author) = (new TestUser(factory, "Ada"), new TestUser(factory, "Author"));
        var (mod, gone) = (new TestUser(factory, "Mod"), new TestUser(factory, "Gone"));
        await author.MeAsync();
        await mod.MeAsync();
        var adaId = await ada.WithHandleAsync("ada-l");
        await ada.ChangeHandleAsync(adaId, "ada");
        await ada.Client.PutJsonAsync($"/api/profiles/{adaId}",
            new { name = "Ada Lovelace", bio = "I count.", links = new[] { "https://ada.example" } }, HttpStatusCode.OK);
        await ada.Client.PutJsonAsync($"/api/profiles/{adaId}/picture", new { data = ProfileTests.Jpeg() }, HttpStatusCode.OK);
        var goneId = await gone.WithHandleAsync();
        var lab = (await ada.CreateTeamAsync("Lab", "lab")).Str("id");
        await ada.Client.PostJsonAsync($"/api/workspaces/{lab}/dev/credit", new { amountUsd = 1 }, HttpStatusCode.OK);
        var app = factory.ClientFor(TestTokens.Service("caxadia-service"));
        var agent = (await app.PostJsonAsync($"/v1/workspaces/{lab}/agents",
            new { product = "caxadia", actorSub = ada.Sub, agentRef = "agent-1", name = "Helper", role = "member", handle = "helper" },
            HttpStatusCode.Created)).GetProperty("agent").Str("agentId");

        var played = new List<string>();
        var hold = "";
        async Task<JsonElement> Play(string name)
        {
            played.Add(name);
            return await app.ExchangeAsync(name,
            [
                ("lab-east", "caxadia"), ("example-user", ada.Sub), ("example-author", author.Sub), ("example-deleted", gone.Sub),
                ("ws_lab", lab), ("ws_ada", adaId), ("ws_gone", goneId), ("agt_1", agent), ("hold_7", hold),
                ("AQID", Convert.ToBase64String("RIFF0000WEBPVP8 "u8)),
                .. new[] { "after=7&", "after=40&", "after=70&" }.Select(after => (after, "after=0&"))
            ]);
        }

        hold = (await Play("reserve")).Str("reservationId");
        await Play("extend");
        await Play("commit");
        hold = (await app.PostJsonAsync("/v1/usage/reservations",
            new { workspaceId = lab, product = "caxadia", accountSub = ada.Sub, meter = "ai_tokens", quantity = 1, idempotencyKey = "answer-8" },
            HttpStatusCode.Created)).Str("reservationId");
        await Play("release");
        await Play("states");
        await Play("workspaces");
        await Play("setting");
        await ada.Client.PutJsonAsync("/api/settings/theme", new { value = "light" }, HttpStatusCode.NoContent);
        await ada.Client.PutJsonAsync("/api/settings/language", new { value = "de" }, HttpStatusCode.NoContent);
        await Play("settings");

        await app.PostJsonAsync("/v1/profiles", new { ids = new[] { adaId, goneId, lab, agent } }, HttpStatusCode.OK);
        await Play("follow");
        await Play("unfollow");
        await Play("block");
        await Play("unblock");
        await app.PutJsonAsync($"/v1/profiles/{adaId}/follows/{lab}", new { }, HttpStatusCode.NoContent);
        await gone.Client.PostJsonAsync("/api/account/delete", new { confirmation = gone.Email }, HttpStatusCode.NoContent);
        await Play("know");
        await Play("changes");
        await Play("deletions");

        await Play("report");
        var reported = (await mod.Client.GetJsonAsync("/api/moderation/cases")).GetProperty("items")[0].Str("id");
        await mod.Client.PutJsonAsync($"/api/moderation/cases/{reported}", new { version = "3", hidden = true, reason = "An advert" }, HttpStatusCode.OK);
        foreach (var hidden in new[] { true, false })
            await mod.Client.PutJsonAsync($"/api/moderation/profiles/{adaId}", new { hidden, reason = "Adverts" }, HttpStatusCode.OK);
        await Play("decisions");

        await ada.Client.PutJsonAsync("/api/account/notifications", new
        {
            activity = true, digest = "weekly", usageAlerts = new { includedUsage = new[] { 80 }, spendLimit = new[] { 100 } }
        }, HttpStatusCode.OK);
        await Play("email");
        await Play("invitation");
        await Play("recipients");
        await Play("bug-reports");
        await Play("bug-report");

        // ConnectorTests plays the one after a connection, and PostgresMarketplaceTests those of the marketplace.
        played.Should().BeEquivalentTo(ContractExamples.Calls.EnumerateObject().Where(call => !call.Value.Str("request").Contains("v1/commerce/"))
            .Select(call => call.Name).Except(["connection"]));
    }

    [Fact]
    public async Task The_claim_has_what_the_apps_read_from_it()
    {
        await using var factory = Factory();
        var (ada, mod) = (new TestUser(factory, "Ada"), new TestUser(factory, "Mod"));
        var team = (await ada.CreateTeamAsync("Studio")).Str("id");
        await mod.Client.PostJsonAsync("/api/operator/grants", new
        {
            requestId = Guid.NewGuid(), action = "grant", product = "caxadia", workspaceId = team, profile = "pro",
            expiresAt = factory.Time.GetUtcNow().AddDays(1), reason = "Trial"
        }, HttpStatusCode.OK);
        var id = await ada.AccountIdAsync();

        var claim = await factory.WithScopeAsync(async services => WorkspacesClaimBuilder.SerializeFor("caxadia",
            await services.GetRequiredService<WorkspacesClaimBuilder>().BuildAsync(id, CancellationToken.None)));

        JsonDocument.Parse(claim).RootElement.ShouldHaveAllOf(
            JsonDocument.Parse(ContractExamples.Workspaces.GetRawText().Replace("stories-east", "caxadia")).RootElement);
    }
}
