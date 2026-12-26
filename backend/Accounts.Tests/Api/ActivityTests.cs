using System.Net;
using System.Text.Json;
using Accounts.Tests.TestSupport;
using FluentAssertions;

namespace Accounts.Tests.Api;

/// <summary>A workspace's activity log (<c>GET /api/workspaces/{ref}/activity</c>): what is recorded, and who may read it.</summary>
public class ActivityTests
{
    private static async Task<List<JsonElement>> ActivityAsync(TestUser user, string team) =>
        (await user.Client.GetJsonAsync($"/api/workspaces/{team}/activity")).GetProperty("items").EnumerateArray().ToList();

    private static string Line(JsonElement e)
    {
        string Name(string property) =>
            e.GetProperty(property).ValueKind == JsonValueKind.Null ? "-" : e.GetProperty(property).Str("name");
        string Value(string property) =>
            e.GetProperty(property).ValueKind == JsonValueKind.Null ? "-" : e.Str(property);
        return $"{e.Str("action")} {Name("actor")}/{Value("actorProduct")} {Name("target")} {Value("subject")} " +
               $"{Value("product")} {Value("from")}>{Value("to")}";
    }

    [Fact]
    public async Task MembershipInvitationsAndAgents_AreLogged_ForOwnersAndAdminsToRead()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var bob = new TestUser(s.Factory, "Bob");
        var cy = new TestUser(s.Factory, "Cy");
        var team = (await ada.CreateTeamAsync("Acme", "acme")).Str("id");
        await s.SubscribeAsync(ada, team, "caxadia", "team", seats: 5);

        await ada.Client.PatchJsonAsync($"/api/workspaces/{team}", new { name = "Acme Labs" }, HttpStatusCode.OK);
        await ada.ChangeHandleAsync(team, "acme-labs");
        var invitation = (await ada.InviteAsync(team, "dee@example.com", "viewer")).GetProperty("invitation");
        await ada.Client.PostJsonAsync($"/api/workspaces/{team}/invitations/{invitation.Str("id")}/resend", null, HttpStatusCode.OK);
        await ada.Client.DeleteAsync($"/api/workspaces/{team}/invitations/{invitation.Str("id")}", HttpStatusCode.NoContent);
        await ada.AddMemberAsync(team, bob, "member");
        await ada.AddMemberAsync(team, cy, "viewer");
        await ada.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{await bob.AccountIdAsync()}", new { role = "admin" }, HttpStatusCode.OK);

        var caxadia = s.Factory.ClientFor(TestTokens.Service("caxadia-service"));
        var agent = (await caxadia.PostJsonAsync($"/v1/workspaces/{team}/agents",
            new { product = "caxadia", actorSub = bob.Sub, agentRef = "scout", name = "Scout", role = "member" },
            HttpStatusCode.Created)).GetProperty("agent").Str("agentId");
        await bob.Client.PatchJsonAsync($"/api/workspaces/{team}/agents/{agent}", new { name = "Scout 2", role = "viewer" }, HttpStatusCode.OK);
        await caxadia.DeleteAsync($"/v1/workspaces/{team}/agents/{agent}?product=caxadia", HttpStatusCode.NoContent);

        await cy.Client.PostJsonAsync($"/api/workspaces/{team}/leave", null, HttpStatusCode.NoContent);
        await ada.Client.PostJsonAsync($"/api/workspaces/{team}/transfer-ownership", new { accountId = await bob.AccountIdAsync() }, HttpStatusCode.OK);
        await bob.Client.DeleteAsync($"/api/workspaces/{team}/members/{await ada.AccountIdAsync()}", HttpStatusCode.NoContent);

        var lines = (await ActivityAsync(bob, team)).Select(Line).Reverse().ToList();
        lines.Should().Equal(
            "workspace.created Ada/- - - - ->Acme",
            "workspace.renamed Ada/- - - - Acme>Acme Labs",
            "workspace.slug_changed Ada/- - - - acme>acme-labs",
            "invitation.sent Ada/- - dee@example.com - ->viewer",
            "invitation.resent Ada/- - dee@example.com - ->viewer",
            "invitation.revoked Ada/- - dee@example.com - ->viewer",
            "invitation.sent Ada/- - bob@example.com - ->member",
            "member.joined Bob/- Bob - - ->member",
            "invitation.sent Ada/- - cy@example.com - ->viewer",
            "member.joined Cy/- Cy - - ->viewer",
            "member.role_changed Ada/- Bob - - member>admin",
            "agent.added Bob/caxadia - Scout caxadia ->member",
            "agent.renamed Bob/- - Scout 2 caxadia Scout>Scout 2",
            "agent.role_changed Bob/- - Scout 2 caxadia member>viewer",
            "agent.removed -/caxadia - Scout 2 caxadia viewer>-",
            "member.left Cy/- Cy - - viewer>-",
            "ownership.transferred Ada/- Bob - - admin>owner",
            "member.removed Bob/- Ada - - admin>-");

        // Only Owners and Admins read it; others in the team are refused, outsiders don't see the team.
        await ada.Client.GetJsonAsync($"/api/workspaces/{team}/activity", HttpStatusCode.NotFound);
        var eve = new TestUser(s.Factory, "Eve");
        await bob.AddMemberAsync(team, eve, "member");
        (await eve.Client.GetJsonAsync($"/api/workspaces/{team}/activity", HttpStatusCode.Forbidden)).Code().Should().Be("insufficient-role");
    }

    [Fact]
    public async Task Billing_IsLogged_AndPagesGoBackInTime()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var team = (await ada.CreateTeamAsync("Acme", "acme")).Str("id");
        await s.SubscribeAsync(ada, team, "chaox", "team", seats: 2);

        await ada.Client.ConfirmPlanAsync($"/api/workspaces/{team}/billing/changes",
            new { products = new[] { "chaox" }, interval = "monthly", seats = 3 }, HttpStatusCode.OK);
        await ada.Client.ConfirmPlanAsync($"/api/workspaces/{team}/billing/changes",
            new { products = new[] { "chaox" }, interval = "monthly", seats = 2 }, HttpStatusCode.OK);
        await ada.Client.DeleteAsync($"/api/workspaces/{team}/billing/changes/pending", HttpStatusCode.OK);
        await ada.Client.PutJsonAsync($"/api/workspaces/{team}/billing/on-demand", new { enabled = true, spendLimitUsd = 250 }, HttpStatusCode.OK);
        await ada.Client.PostJsonAsync($"/api/workspaces/{team}/billing/cancel", null, HttpStatusCode.OK);
        await ada.Client.PostJsonAsync($"/api/workspaces/{team}/billing/resume", null, HttpStatusCode.OK);

        var lines = (await ActivityAsync(ada, team)).Select(Line).Reverse().Skip(1).ToList();
        lines.Should().Equal(
            "billing.plan_changed Ada/- - - - Team · Chaox · Monthly · 2 seats>Team · Chaox · Monthly · 3 seats",
            "billing.change_scheduled Ada/- - - - Team · Chaox · Monthly · 3 seats>Team · Chaox · Monthly · 2 seats",
            "billing.change_dropped Ada/- - - - Team · Chaox · Monthly · 2 seats>Team · Chaox · Monthly · 3 seats",
            "billing.on_demand_changed Ada/- - - - off>on, up to $250",
            "billing.cancelled Ada/- - - - Team · Chaox · Monthly · 3 seats>-",
            "billing.resumed Ada/- - - - Team · Chaox · Monthly · 3 seats>-");

        var first = await ada.Client.GetJsonAsync($"/api/workspaces/{team}/activity?limit=4");
        first.GetProperty("items").GetArrayLength().Should().Be(4);
        var next = first.Str("nextCursor");
        var second = await ada.Client.GetJsonAsync($"/api/workspaces/{team}/activity?limit=4&cursor={next}");
        second.GetProperty("items").GetArrayLength().Should().Be(3);
        second.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);
        second.GetProperty("items")[2].Str("action").Should().Be("workspace.created");
    }
}
