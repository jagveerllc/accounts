using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Accounts.Application.Billing;
using Accounts.Application.ClaimSync;
using Accounts.Domain.Workspaces;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

/// <summary>
/// The workspace service API (<c>/v1/workspaces</c>, <c>/v1/accounts</c>) as Caxadia's service client uses it, and
/// agents counted at every seat and member checkpoint of the account center.
/// </summary>
public class WorkspaceServiceTests
{
    private static HttpClient Caxadia(AccountsApiFactory factory) =>
        factory.ClientFor(TestTokens.Service("caxadia-service"));

    /// <summary>A Team on Caxadia's Team tier with <paramref name="seats"/> paid seats.</summary>
    private static async Task<(string Team, FakeStripe.FakeSubscription Subscription)> CaxadiaTeamAsync(
        BillingSetup s, TestUser owner, int seats, string slug = "acme")
    {
        var team = (await owner.CreateTeamAsync("Acme", slug)).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "caxadia", "team", seats: seats);
        return (team, subscription);
    }

    private static Task<JsonElement> CreateAgentAsync(
        HttpClient caxadia, string team, string actorSub, string agentRef, string role = "member",
        HttpStatusCode expected = HttpStatusCode.Created, string name = "Scout") =>
        caxadia.PostJsonAsync($"/v1/workspaces/{team}/agents",
            new { product = "caxadia", actorSub, agentRef, name, role }, expected);

    private static Task<JsonElement> StateAsync(HttpClient caxadia, string workspace, HttpStatusCode expected = HttpStatusCode.OK) =>
        caxadia.GetJsonAsync($"/v1/workspaces/{workspace}?product=caxadia", expected);

    private static string[] Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString()!).ToArray();

    // --- Authentication -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Auth_NeedsTheServiceAudience_AnAppsClient_AndItsOwnProduct()
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var url = $"/v1/workspaces/{personal}?product=caxadia";
        var create = new { product = "caxadia", actorSub = owner.Sub, agentRef = "a1", name = "Scout", role = "member" };

        // Not a service token for this API: wrong audience, or an account-center user token.
        (await factory.ClientFor(TestTokens.Service("caxadia-service", audience: "account-center")).GetAsync(url))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await owner.Client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await factory.CreateClient().GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await Caxadia(factory).GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK);

        // A client that is no app's, and an app's client asking for another app.
        (await factory.ClientFor(TestTokens.Service("other-service")).GetJsonAsync(url, HttpStatusCode.Forbidden))
            .Code().Should().Be("unknown-client");
        (await Caxadia(factory).GetJsonAsync($"/v1/workspaces/{personal}?product=chaox", HttpStatusCode.Forbidden))
            .Code().Should().Be("product-mismatch");
        (await Caxadia(factory).PostJsonAsync($"/v1/workspaces/{personal}/agents", create with { }, HttpStatusCode.Conflict))
            .Code().Should().Be("team-only", "the product check passes for caxadia");
        (await Caxadia(factory).PostJsonAsync($"/v1/workspaces/{personal}/agents",
            new { product = "arxtic", actorSub = owner.Sub, agentRef = "a1", name = "Scout", role = "member" }, HttpStatusCode.Forbidden))
            .Code().Should().Be("product-mismatch");
        (await Caxadia(factory).PostJsonAsync("/v1/workspaces/state", new { product = "chaox", workspaceIds = new[] { personal } },
            HttpStatusCode.Forbidden)).Code().Should().Be("product-mismatch");
        (await Caxadia(factory).GetJsonAsync($"/v1/accounts/{owner.Sub}/workspaces?product=chaox", HttpStatusCode.Forbidden))
            .Code().Should().Be("product-mismatch");
        (await Caxadia(factory).GetJsonAsync($"/v1/workspaces/{personal}", HttpStatusCode.BadRequest))
            .Code().Should().Be("product-required");

        // Usage is reported for the caller's own product too.
        var usage = new { workspaceId = personal, product = "caxadia", accountSub = owner.Sub, meter = "ai_tokens", quantity = 1, idempotencyKey = "k" };
        (await Caxadia(factory).PostJsonAsync("/v1/usage/reservations", usage with { product = "biostox" },
            HttpStatusCode.Forbidden)).Code().Should().Be("product-mismatch");
    }

    // --- Reads ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task State_OfAPersonalWorkspace_IsWhatTheClaimCarries()
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");

        var state = await StateAsync(Caxadia(factory), personal);

        state.Str("workspaceId").Should().Be(personal);
        state.Str("kind").Should().Be("personal");
        state.GetProperty("deleted").GetBoolean().Should().BeFalse();
        state.GetProperty("v").GetInt64().Should().Be(1);
        state.Str("tier").Should().Be("free");
        Strings(state.GetProperty("features")).Should().Equal("agent_members", "ai", "long_form", "team_publishing");
        state.GetProperty("limits").EnumerateObject().Select(l => l.Name).Should().Equal(["monthly_delivery_mb", "spaces", "storage_mb"], "a Personal workspace carries no members limit");
        state.GetProperty("paidThrough").ValueKind.Should().Be(JsonValueKind.Null);
        state.GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null);
        state.GetProperty("agents").GetArrayLength().Should().Be(0);
        state.GetProperty("seats").GetProperty("used").GetInt32().Should().Be(1);
        state.GetProperty("seats").GetProperty("max").ValueKind.Should().Be(JsonValueKind.Null);
        state.GetProperty("members").GetProperty("count").GetInt32().Should().Be(1);
        state.GetProperty("members").GetProperty("max").GetInt32().Should().Be(1);
        state.GetProperty("checkedAt").GetDateTime().Should().Be(factory.Time.GetUtcNow().UtcDateTime);

        (await StateAsync(Caxadia(factory), "ws_01jbx3w2k0nowhere000000000", HttpStatusCode.NotFound)).Code().Should().Be("workspace-not-found");
        (await StateAsync(Caxadia(factory), "not-an-id", HttpStatusCode.NotFound)).Code().Should().Be("workspace-not-found");
        (await StateAsync(Caxadia(factory), personal.ToUpperInvariant())).Str("workspaceId").Should().Be(personal);
    }

    [Fact]
    public async Task State_OfAPaidTeam_HasTheTierSeatsAgents_AndValidUntilWhenCancelling_ThenDeletedIsFree()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var (team, subscription) = await CaxadiaTeamAsync(s, owner, seats: 3);
        var caxadia = Caxadia(s.Factory);
        await CreateAgentAsync(caxadia, team, owner.Sub, "6f9619ff-8b86-d011-b42d-00c04fc964ff");

        var state = await StateAsync(caxadia, team);
        state.Str("kind").Should().Be("team");
        state.Str("slug").Should().Be("acme");
        state.Str("name").Should().Be("Acme");
        state.Str("tier").Should().Be("team");
        Strings(state.GetProperty("features")).Should().Equal("agent_members", "ai", "long_form", "paid_badge", "team_publishing");
        state.GetProperty("limits").EnumerateObject().Select(l => l.Name).Should().Equal(["monthly_delivery_mb", "spaces", "storage_mb"], "members is unlimited on Team");
        state.GetProperty("paidThrough").GetDateTime().Should().Be(subscription.PeriodEnd);
        state.GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null, "nothing is scheduled while it renews");
        var agent = state.GetProperty("agents").EnumerateArray().Single();
        agent.Str("agentId").Should().StartWith("agt_");
        agent.Str("agentRef").Should().Be("6f9619ff-8b86-d011-b42d-00c04fc964ff");
        agent.Str("name").Should().Be("Scout");
        agent.Str("role").Should().Be("member");
        state.GetProperty("seats").GetProperty("used").GetInt32().Should().Be(2);
        state.GetProperty("seats").GetProperty("max").GetInt32().Should().Be(3);
        state.GetProperty("members").GetProperty("count").GetInt32().Should().Be(2);
        state.GetProperty("members").GetProperty("max").ValueKind.Should().Be(JsonValueKind.Null);

        // Cancelling keeps everything until the paid period ends, and says until when.
        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/cancel", null, HttpStatusCode.OK);
        var cancelling = await StateAsync(caxadia, team);
        cancelling.Str("tier").Should().Be("team");
        cancelling.GetProperty("validUntil").GetDateTime().Should().Be(subscription.PeriodEnd);
        (await caxadia.GetJsonAsync($"/v1/accounts/{owner.Sub}/workspaces?product=caxadia")).GetProperty("workspaces")
            .EnumerateArray().Single(w => w.Str("id") == team).GetProperty("validUntil").GetDateTime().Should().Be(subscription.PeriodEnd);

        // A deleted team is answered: Free, no features, no agents (deleting the team removed them).
        await owner.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);
        var deleted = await StateAsync(caxadia, team);
        deleted.GetProperty("deleted").GetBoolean().Should().BeTrue();
        deleted.Str("tier").Should().Be("free");
        deleted.GetProperty("features").GetArrayLength().Should().Be(0);
        deleted.GetProperty("agents").GetArrayLength().Should().Be(0);
        deleted.GetProperty("v").GetInt64().Should().BeGreaterThan(state.GetProperty("v").GetInt64());
        (await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().Agents.CountAsync())).Should().Be(0);
        (await CreateAgentAsync(caxadia, team, owner.Sub, "a2", expected: HttpStatusCode.NotFound)).Code().Should().Be("workspace-not-found");
    }

    /// <summary>
    /// A cancelled plan ends at its period end, whenever Stripe's deletion event arrives: <c>validUntil</c> is that
    /// moment until then, and from then on the state is Free with nothing scheduled.
    /// </summary>
    [Fact]
    public async Task State_PastACancelledPlansPeriodEnd_IsFree_BeforeStripeSaysItEnded()
    {
        await using var s = BillingSetup.Create(services: AccountsApiFactory.NoFreeAgents);
        var owner = new TestUser(s.Factory, "Owner");
        var (team, subscription) = await CaxadiaTeamAsync(s, owner, seats: 3);
        var caxadia = Caxadia(s.Factory);
        await CreateAgentAsync(caxadia, team, owner.Sub, "a1");
        JsonElement Entry(JsonElement workspaces) => workspaces.GetProperty("workspaces").EnumerateArray().Single(w => w.Str("id") == team);

        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/cancel", null, HttpStatusCode.OK);
        var cancelling = await StateAsync(caxadia, team);
        cancelling.Str("tier").Should().Be("team");
        cancelling.GetProperty("validUntil").GetDateTime().Should().Be(subscription.PeriodEnd);
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddSeconds(-1));
        (await StateAsync(caxadia, team)).Str("tier").Should().Be("team");

        // The period ends; Stripe still says active (its deletion event can take days).
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd);
        var ended = await StateAsync(caxadia, team);
        ended.Str("tier").Should().Be("free");
        Strings(ended.GetProperty("features")).Should().Equal("ai", "long_form", "team_publishing");
        ended.GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null, "nothing else is scheduled");
        ended.GetProperty("paidThrough").GetDateTime().Should().Be(subscription.PeriodEnd);
        ended.GetProperty("seats").GetProperty("max").ValueKind.Should().Be(JsonValueKind.Null, "no paid seats");
        ended.GetProperty("members").GetProperty("max").GetInt32().Should().Be(5, "Free teams allow five members");
        ended.GetProperty("agents").GetArrayLength().Should().Be(1, "agents stay after a downgrade");
        var account = Entry(await caxadia.GetJsonAsync($"/v1/accounts/{owner.Sub}/workspaces?product=caxadia"));
        account.GetProperty("products").GetProperty("caxadia").Str("tier").Should().Be("free");
        account.GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null);
        (await CreateAgentAsync(caxadia, team, owner.Sub, "a2", expected: HttpStatusCode.PaymentRequired))
            .Code().Should().Be("feature-not-included");
    }

    [Fact]
    public async Task States_InABatch_KeepTheOrder_AndListTheMissing()
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        const string missing = "ws_01jbx3w2k0nowhere000000000";

        var result = await Caxadia(factory).PostJsonAsync("/v1/workspaces/state",
            new { product = "caxadia", workspaceIds = new[] { team, missing, personal, team, "junk" } }, HttpStatusCode.OK);

        result.GetProperty("workspaces").EnumerateArray().Select(w => w.Str("workspaceId")).Should().Equal(team, personal);
        Strings(result.GetProperty("missing")).Should().Equal(missing, "junk");
        result.GetProperty("workspaces")[0].GetProperty("members").GetProperty("max").GetInt32().Should().Be(5, "Free teams allow five members");

        (await Caxadia(factory).PostJsonAsync("/v1/workspaces/state", new { product = "caxadia", workspaceIds = Array.Empty<string>() },
            HttpStatusCode.BadRequest)).Code().Should().Be("validation");
        (await Caxadia(factory).PostJsonAsync("/v1/workspaces/state",
            new { product = "caxadia", workspaceIds = Enumerable.Range(0, 101).Select(i => $"ws_{i}").ToArray() },
            HttpStatusCode.BadRequest)).Code().Should().Be("validation");
    }

    [Theory]
    [InlineData("arxtic")]
    [InlineData("biostox")]
    [InlineData("chaox")]
    public async Task TheOtherProducts_ReadWhichOfTheirTeamsWereDeleted_ButManageNoAgents(string product)
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner");
        var kept = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var gone = (await owner.CreateTeamAsync("Old", "old-team")).Str("id");
        await owner.Client.DeleteAsync($"/api/workspaces/{gone}", HttpStatusCode.NoContent);
        var client = factory.ClientFor(TestTokens.Service($"{product}-service"));

        var result = await client.PostJsonAsync("/v1/workspaces/state",
            new { product, workspaceIds = new[] { kept, gone } }, HttpStatusCode.OK);

        var states = result.GetProperty("workspaces").EnumerateArray().ToDictionary(w => w.Str("workspaceId"));
        states[kept].GetProperty("deleted").GetBoolean().Should().BeFalse();
        states[gone].GetProperty("deleted").GetBoolean().Should().BeTrue();
        (await client.PostJsonAsync("/v1/workspaces/state", new { product = "caxadia", workspaceIds = new[] { kept } },
            HttpStatusCode.Forbidden)).Code().Should().Be("product-mismatch");
        (await client.PostJsonAsync($"/v1/workspaces/{kept}/agents",
            new { product, actorSub = owner.Sub, agentRef = "a1", name = "Scout", role = "member" }, HttpStatusCode.PaymentRequired))
            .Code().Should().Be("feature-not-included", "no tier of the app has agent_members");
    }

    [Fact]
    public async Task AccountWorkspaces_AreExactlyTheClaimEntries_PlusValidUntil()
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, bob, "viewer");
        await owner.CreateTeamAsync("Zeta", "zeta");
        var accountId = await bob.AccountIdAsync();

        var result = await Caxadia(factory).GetJsonAsync($"/v1/accounts/{bob.Sub}/workspaces?product=caxadia");

        result.Str("sub").Should().Be(bob.Sub);
        var entries = JsonNode.Parse(result.GetProperty("workspaces").GetRawText())!.AsArray();
        entries.Should().HaveCount(2, "Bob's Personal workspace and Acme; Zeta isn't his");
        foreach (var entry in entries)
        {
            entry!.AsObject().ContainsKey("validUntil").Should().BeTrue();
            entry["validUntil"].Should().BeNull("no billing, nothing scheduled");
            entry.AsObject().Remove("validUntil");
        }
        var claim = await factory.WithScopeAsync(async sp =>
            WorkspacesClaimBuilder.SerializeFor("caxadia", await sp.GetRequiredService<WorkspacesClaimBuilder>().BuildAsync(accountId, default)));
        JsonNode.DeepEquals(entries, JsonNode.Parse(claim)).Should().BeTrue($"{entries.ToJsonString()} should equal {claim}");
        entries[1]!["role"]!.GetValue<string>().Should().Be("viewer");

        (await Caxadia(factory).GetJsonAsync("/v1/accounts/sub-nobody/workspaces?product=caxadia", HttpStatusCode.NotFound))
            .Code().Should().Be("account-not-found");
    }

    // --- Agent writes ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task CreateAgent_TakesASeat_IsIdempotent_AndViewersAreFree()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var admin = new TestUser(s.Factory, "Admin");
        var (team, _) = await CaxadiaTeamAsync(s, owner, seats: 3);
        await owner.AddMemberAsync(team, admin, "admin");
        var caxadia = Caxadia(s.Factory);

        var response = await caxadia.PostAsync($"/v1/workspaces/{team}/agents", System.Net.Http.Json.JsonContent.Create(
            new { product = "caxadia", actorSub = admin.Sub, agentRef = "ref-1", name = "  Scout  ", role = "member" }));
        var created = await ApiExtensions.ReadAsync(response, HttpStatusCode.Created);
        var agentId = created.GetProperty("agent").Str("agentId");
        response.Headers.Location!.ToString().Should().Be($"/v1/workspaces/{team}/agents/{agentId}");
        created.GetProperty("agent").Str("name").Should().Be("Scout");
        created.GetProperty("agent").Str("agentRef").Should().Be("ref-1");
        created.GetProperty("seats").GetProperty("used").GetInt32().Should().Be(3);
        created.GetProperty("seats").GetProperty("max").GetInt32().Should().Be(3);
        created.GetProperty("members").GetProperty("count").GetInt32().Should().Be(3);

        // The same agentRef again: the existing agent, unchanged.
        var again = await CreateAgentAsync(caxadia, team, owner.Sub, "ref-1", role: "viewer", expected: HttpStatusCode.OK, name: "Other");
        again.GetProperty("agent").Str("agentId").Should().Be(agentId);
        again.GetProperty("agent").Str("role").Should().Be("member");
        again.GetProperty("agent").Str("name").Should().Be("Scout");

        // Seats are full: a Member agent is refused with a link to make room; a Viewer agent takes no seat.
        var full = await CreateAgentAsync(caxadia, team, owner.Sub, "ref-2", expected: HttpStatusCode.Conflict);
        full.Code().Should().Be("seat-limit");
        full.GetProperty("type").GetString().Should().Be("seat-limit");
        full.GetProperty("links").Str("manageWorkspace").Should().Be($"{AccountsApiFactory.PublicUrl}/w/{team}/members");
        var viewer = await CreateAgentAsync(caxadia, team, owner.Sub, "ref-2", role: "Viewer");
        viewer.GetProperty("agent").Str("role").Should().Be("viewer");
        viewer.GetProperty("seats").GetProperty("used").GetInt32().Should().Be(3);
        viewer.GetProperty("members").GetProperty("count").GetInt32().Should().Be(4);

        var agents = (await StateAsync(caxadia, team)).GetProperty("agents").EnumerateArray().ToList();
        agents.Select(a => a.Str("agentRef")).Should().BeEquivalentTo(["ref-1", "ref-2"], "oldest first; same-instant ties by ID");
    }

    [Fact]
    public async Task CreateAgent_Refusals()
    {
        await using var s = BillingSetup.Create(services: AccountsApiFactory.Catalog(c => c.Products["caxadia"].Tiers["team"].Limits!["members"] = 3) +
            AccountsApiFactory.NoFreeAgents);
        var owner = new TestUser(s.Factory, "Owner");
        var member = new TestUser(s.Factory, "Member");
        var outsider = new TestUser(s.Factory, "Outsider");
        await outsider.MeAsync();
        var (team, _) = await CaxadiaTeamAsync(s, owner, seats: 5);
        await owner.AddMemberAsync(team, member, "member");
        var free = (await owner.CreateTeamAsync("Free team", "free-team")).Str("id");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var caxadia = Caxadia(s.Factory);

        (await CreateAgentAsync(caxadia, team, outsider.Sub, "r", expected: HttpStatusCode.Forbidden)).Code().Should().Be("not-a-member");
        (await CreateAgentAsync(caxadia, team, "sub-without-account", "r", expected: HttpStatusCode.Forbidden)).Code().Should().Be("not-a-member");
        (await CreateAgentAsync(caxadia, team, member.Sub, "r", expected: HttpStatusCode.Forbidden)).Code().Should().Be("role-not-allowed");
        foreach (var role in new[] { "owner", "admin", "boss", "2", "" })
            (await CreateAgentAsync(caxadia, team, owner.Sub, "r", role: role, expected: HttpStatusCode.BadRequest)).Code()
                .Should().Be("invalid-role", "'{0}' isn't an agent role", role);
        (await CreateAgentAsync(caxadia, personal, owner.Sub, "r", expected: HttpStatusCode.Conflict)).Code().Should().Be("team-only");
        (await CreateAgentAsync(caxadia, "ws_01jbx3w2k0nowhere000000000", owner.Sub, "r", expected: HttpStatusCode.NotFound))
            .Code().Should().Be("workspace-not-found");
        (await CreateAgentAsync(caxadia, team, owner.Sub, "r", name: " ", expected: HttpStatusCode.BadRequest)).Code().Should().Be("invalid-name");
        (await CreateAgentAsync(caxadia, team, owner.Sub, "r", name: new string('x', 101), expected: HttpStatusCode.BadRequest))
            .Code().Should().Be("invalid-name");
        (await CreateAgentAsync(caxadia, team, owner.Sub, "has space", expected: HttpStatusCode.BadRequest)).Code().Should().Be("validation");

        // A plan without agent_members.
        var notIncluded = await CreateAgentAsync(caxadia, free, owner.Sub, "r", role: "viewer", expected: HttpStatusCode.PaymentRequired);
        notIncluded.Code().Should().Be("feature-not-included");
        notIncluded.Str("feature").Should().Be("agent_members");
        notIncluded.Str("product").Should().Be("caxadia");
        notIncluded.GetProperty("links").Str("upgrade").Should().Be($"{AccountsApiFactory.PublicUrl}/w/{free}/billing?product=caxadia");

        // The members limit (3 here) counts people and agents, Viewers included.
        await CreateAgentAsync(caxadia, team, owner.Sub, "v1", role: "viewer");
        var limit = await CreateAgentAsync(caxadia, team, owner.Sub, "v2", role: "viewer", expected: HttpStatusCode.Conflict);
        limit.Code().Should().Be("member-limit");
        limit.GetProperty("links").Str("manageWorkspace").Should().EndWith($"/w/{team}/members");
        (await owner.InviteAsync(team, "dave@example.com", "viewer", HttpStatusCode.Conflict)).Code().Should().Be("member-limit");
        (await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().Agents.CountAsync())).Should().Be(1);
    }

    [Fact]
    public async Task UpdateAndRemoveAgent()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var member = new TestUser(s.Factory, "Member");
        var (team, _) = await CaxadiaTeamAsync(s, owner, seats: 2);
        await owner.AddMemberAsync(team, member, "viewer");
        var caxadia = Caxadia(s.Factory);
        var scout = (await CreateAgentAsync(caxadia, team, owner.Sub, "scout", role: "viewer")).GetProperty("agent").Str("agentId");
        var other = (await CreateAgentAsync(caxadia, team, owner.Sub, "other")).GetProperty("agent").Str("agentId");
        var url = $"/v1/workspaces/{team}/agents/{scout}";

        var renamed = await caxadia.PatchJsonAsync(url, new { product = "caxadia", actorSub = owner.Sub, name = "Scout 2" }, HttpStatusCode.OK);
        renamed.GetProperty("agent").Str("name").Should().Be("Scout 2");
        renamed.GetProperty("agent").Str("role").Should().Be("viewer");
        (await caxadia.PatchJsonAsync(url, new { product = "caxadia", actorSub = owner.Sub, role = "member" }, HttpStatusCode.Conflict))
            .Code().Should().Be("seat-limit", "the owner and the other agent take both seats");
        (await caxadia.PatchJsonAsync(url, new { product = "caxadia", actorSub = owner.Sub, role = "owner" }, HttpStatusCode.BadRequest))
            .Code().Should().Be("invalid-role");
        (await caxadia.PatchJsonAsync(url, new { product = "caxadia", actorSub = member.Sub, role = "viewer" }, HttpStatusCode.Forbidden))
            .Code().Should().Be("role-not-allowed");
        (await caxadia.PatchJsonAsync(url, new { product = "caxadia", actorSub = owner.Sub }, HttpStatusCode.BadRequest))
            .Code().Should().Be("validation");
        (await caxadia.PatchJsonAsync($"/v1/workspaces/{team}/agents/agt_01jbx3w2k0nowhere000000000",
            new { product = "caxadia", actorSub = owner.Sub, role = "viewer" }, HttpStatusCode.NotFound)).Code().Should().Be("agent-not-found");

        // Making the other agent a Viewer frees a seat, which Scout then takes.
        (await caxadia.PatchJsonAsync($"/v1/workspaces/{team}/agents/{other}", new { product = "caxadia", actorSub = owner.Sub, role = "viewer" },
            HttpStatusCode.OK)).GetProperty("seats").GetProperty("used").GetInt32().Should().Be(1);
        (await caxadia.PatchJsonAsync(url, new { product = "caxadia", actorSub = owner.Sub, role = "member" }, HttpStatusCode.OK))
            .GetProperty("seats").GetProperty("used").GetInt32().Should().Be(2);

        // Another product sees none of Caxadia's agents and can't change or remove them; the seat still counts for it.
        var chaox = s.Factory.ClientFor(TestTokens.Service("chaox-service"));
        var chaoxState = await chaox.GetJsonAsync($"/v1/workspaces/{team}?product=chaox");
        chaoxState.GetProperty("agents").GetArrayLength().Should().Be(0);
        chaoxState.GetProperty("seats").GetProperty("used").GetInt32().Should().Be(2);
        (await chaox.PatchJsonAsync($"/v1/workspaces/{team}/agents/{scout}", new { product = "chaox", actorSub = owner.Sub, name = "x" },
            HttpStatusCode.NotFound)).Code().Should().Be("agent-not-found");
        await chaox.DeleteAsync($"/v1/workspaces/{team}/agents/{scout}?product=chaox", HttpStatusCode.NoContent);
        (await StateAsync(caxadia, team)).GetProperty("agents").GetArrayLength().Should().Be(2, "chaox's delete found nothing of its own");

        // Removal: by an Owner or Admin when an actor is named, by the product alone otherwise; again is fine.
        (await caxadia.DeleteAsync($"{url}?product=caxadia&actorSub={member.Sub}", HttpStatusCode.Forbidden)).Code().Should().Be("role-not-allowed");
        await caxadia.DeleteAsync($"{url}?product=caxadia&actorSub={owner.Sub}", HttpStatusCode.NoContent);
        await caxadia.DeleteAsync($"{url}?product=caxadia", HttpStatusCode.NoContent);
        await caxadia.DeleteAsync($"/v1/workspaces/{team}/agents/{other}?product=caxadia", HttpStatusCode.NoContent);
        (await caxadia.DeleteAsync($"/v1/workspaces/ws_01jbx3w2k0nowhere000000000/agents/{other}?product=caxadia", HttpStatusCode.NotFound))
            .Code().Should().Be("workspace-not-found");
        var state = await StateAsync(caxadia, team);
        state.GetProperty("agents").GetArrayLength().Should().Be(0);
        state.GetProperty("seats").GetProperty("used").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task AfterTheSubscriptionEnds_AgentsStay_ButCantBeAddedOrRaised_AndTheyStillCountAtCheckout()
    {
        await using var s = BillingSetup.Create(services: AccountsApiFactory.NoFreeAgents);
        var owner = new TestUser(s.Factory, "Owner");
        var (team, subscription) = await CaxadiaTeamAsync(s, owner, seats: 3);
        var caxadia = Caxadia(s.Factory);
        var member = (await CreateAgentAsync(caxadia, team, owner.Sub, "m")).GetProperty("agent").Str("agentId");
        var viewer = (await CreateAgentAsync(caxadia, team, owner.Sub, "v", role: "viewer")).GetProperty("agent").Str("agentId");

        subscription.Status = "canceled";
        await s.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(subscription));

        var state = await StateAsync(caxadia, team);
        state.Str("tier").Should().Be("free");
        Strings(state.GetProperty("features")).Should().Equal("ai", "long_form", "team_publishing");
        state.GetProperty("agents").GetArrayLength().Should().Be(2, "agents are only removed by the product or with the team");
        (await CreateAgentAsync(caxadia, team, owner.Sub, "new", role: "viewer", expected: HttpStatusCode.PaymentRequired))
            .Code().Should().Be("feature-not-included");
        (await caxadia.PatchJsonAsync($"/v1/workspaces/{team}/agents/{viewer}", new { product = "caxadia", actorSub = owner.Sub, role = "member" },
            HttpStatusCode.PaymentRequired)).Str("feature").Should().Be("agent_members");
        (await caxadia.PatchJsonAsync($"/v1/workspaces/{team}/agents/{member}", new { product = "caxadia", actorSub = owner.Sub, role = "viewer" },
            HttpStatusCode.OK)).GetProperty("agent").Str("role").Should().Be("viewer", "lowering never needs the feature");
        (await caxadia.PatchJsonAsync($"/v1/workspaces/{team}/agents/{member}", new { product = "caxadia", actorSub = owner.Sub, name = "Renamed" },
            HttpStatusCode.OK)).GetProperty("agent").Str("name").Should().Be("Renamed");

        // Buying again counts the agent that is a Member (made one directly: the API refuses it without the feature).
        await s.Factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var workspace = await db.Workspaces.Include(w => w.Members).SingleAsync(w => w.Id == team);
            workspace.ChangeAgent(workspace.Members.Single().AccountId, "caxadia", member, WorkspaceRole.Member, null, MembershipCaps.None, DateTime.UtcNow);
            await db.SaveChangesAsync();
        });
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/checkout",
            new { product = "caxadia", tier = "team", interval = "monthly", seats = 1 }, HttpStatusCode.BadRequest)).Code().Should().Be("seats-below-members");
        var checkout = await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/checkout",
            new { product = "caxadia", tier = "team", interval = "monthly" }, HttpStatusCode.OK);
        s.Stripe.SubscriptionCheckouts[FakeStripe.SessionIdFrom(checkout.Str("url"))].Lines.Single().Quantity
            .Should().Be(2, "the owner and the Member agent; the Viewer agent is free");
    }

    // --- Agents at the account center's checkpoints ---------------------------------------------------------------

    [Fact]
    public async Task MemberAgents_TakeSeats_AtEveryAccountCenterCheckpoint()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var bob = new TestUser(s.Factory, "Bob");
        var carol = new TestUser(s.Factory, "Carol");
        var (team, _) = await CaxadiaTeamAsync(s, owner, seats: 3);
        await owner.AddMemberAsync(team, bob, "viewer");
        var pending = await owner.InviteAsync(team, carol.Email, "member");
        var caxadia = Caxadia(s.Factory);
        await CreateAgentAsync(caxadia, team, owner.Sub, "a1", name: "Alpha");
        var beta = (await CreateAgentAsync(caxadia, team, owner.Sub, "a2", name: "Beta")).GetProperty("agent").Str("agentId");
        var bobId = await bob.AccountIdAsync();

        // Owner + 2 Member agents = 3 of 3 seats: every place a person would take a seat refuses.
        (await carol.AcceptAsync(pending.Str("acceptUrl"), HttpStatusCode.Conflict)).Code().Should().Be("seat-limit");
        (await owner.InviteAsync(team, "dave@example.com", "member", HttpStatusCode.Conflict)).Code().Should().Be("seat-limit");
        await owner.InviteAsync(team, "dave@example.com", "viewer");
        (await owner.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{bobId}", new { role = "member" }, HttpStatusCode.Conflict))
            .Code().Should().Be("seat-limit");
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/transfer-ownership", new { accountId = bobId }, HttpStatusCode.Conflict))
            .Code().Should().Be("seat-limit");
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/changes",
            new { products = new[] { "caxadia" }, interval = "monthly", seats = 2 }, HttpStatusCode.Conflict)).Code().Should().Be("seats-below-members");

        // What the account center shows counts them.
        var entitlements = await owner.Client.GetJsonAsync($"/api/workspaces/{team}/entitlements");
        entitlements.GetProperty("seats").GetProperty("count").GetInt32().Should().Be(3);
        entitlements.GetProperty("seats").GetProperty("limit").GetInt32().Should().Be(3);
        entitlements.GetProperty("members").GetProperty("count").GetInt32().Should().Be(4);
        var workspace = await bob.Client.GetJsonAsync($"/api/workspaces/{team}");
        workspace.GetProperty("memberCount").GetInt32().Should().Be(2);
        workspace.GetProperty("agentCount").GetInt32().Should().Be(2);
        var agents = await bob.Client.GetJsonAsync($"/api/workspaces/{team}/agents");
        agents.EnumerateArray().Select(a => a.Str("name")).Should().Equal("Alpha", "Beta");
        agents[0].Str("product").Should().Be("caxadia");
        agents[0].Str("productName").Should().Be("Caxadia");
        agents[0].Str("role").Should().Be("member");
        agents[0].GetProperty("billable").GetBoolean().Should().BeTrue();
        agents[0].Str("createdByName").Should().Be("Owner");
        agents[0].TryGetProperty("createdBySub", out _).Should().BeFalse("the creator's subject isn't shown to the team");
        (await carol.Client.GetJsonAsync($"/api/workspaces/{team}/agents", HttpStatusCode.NotFound)).Code().Should().Be("workspace-not-found");
        (await bob.Client.GetJsonAsync($"/api/workspaces/{team}/members")).GetArrayLength().Should().Be(2, "people only");

        // A Viewer agent frees the seat.
        await caxadia.PatchJsonAsync($"/v1/workspaces/{team}/agents/{beta}", new { product = "caxadia", actorSub = owner.Sub, role = "viewer" }, HttpStatusCode.OK);
        await carol.AcceptAsync(pending.Str("acceptUrl"));
    }

    [Fact]
    public async Task EnforcePaidSeats_CountsMemberAgents()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var (team, subscription) = await CaxadiaTeamAsync(s, owner, seats: 1);
        // Two Member agents got in by a path that skipped the seat check, plus a Viewer agent.
        await s.Factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var workspace = await db.Workspaces.Include(w => w.Members).SingleAsync(w => w.Id == team);
            var ownerId = workspace.Members.Single().AccountId;
            workspace.AddAgent(ownerId, "caxadia", "m1", "One", WorkspaceRole.Member, owner.Sub, MembershipCaps.None, DateTime.UtcNow);
            workspace.AddAgent(ownerId, "caxadia", "m2", "Two", WorkspaceRole.Member, owner.Sub, MembershipCaps.None, DateTime.UtcNow);
            workspace.AddAgent(ownerId, "caxadia", "v1", "Three", WorkspaceRole.Viewer, owner.Sub, MembershipCaps.None, DateTime.UtcNow);
            await db.SaveChangesAsync();
        });

        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(-30));
        (await s.RunAsync(new EnforcePaidSeatsCommand())).Should().Be(1);
        subscription.Items.Single().Quantity.Should().Be(3, "the owner and two Member agents; the Viewer agent is free");
        (await s.RunAsync(new EnforcePaidSeatsCommand())).Should().Be(0);
    }

    [Fact]
    public async Task AgentChanges_NeverTouchTheClaim_AndAgentsAreInNobodysClaim()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var (team, _) = await CaxadiaTeamAsync(s, owner, seats: 3);
        var caxadia = Caxadia(s.Factory);
        await s.Factory.ProcessClaimSyncAsync();
        async Task<(int Queued, long Revision, uint Version)> SnapshotAsync() =>
            await s.Factory.WithScopeAsync(async sp =>
            {
                var db = sp.GetRequiredService<AccountsDbContext>();
                var workspace = await db.Workspaces.AsNoTracking().SingleAsync(w => w.Id == team);
                return (await db.ClaimSyncRequests.CountAsync(), workspace.ClaimRevision, workspace.Version);
            });
        var before = await SnapshotAsync();
        before.Queued.Should().Be(0);

        var agent = (await CreateAgentAsync(caxadia, team, owner.Sub, "a1")).GetProperty("agent").Str("agentId");
        await caxadia.PatchJsonAsync($"/v1/workspaces/{team}/agents/{agent}", new { product = "caxadia", actorSub = owner.Sub, role = "viewer", name = "B" }, HttpStatusCode.OK);
        await caxadia.DeleteAsync($"/v1/workspaces/{team}/agents/{agent}?product=caxadia", HttpStatusCode.NoContent);
        await CreateAgentAsync(caxadia, team, owner.Sub, "a2");

        var after = await SnapshotAsync();
        after.Queued.Should().Be(0, "agents are in nobody's claim");
        after.Revision.Should().Be(before.Revision);
        after.Version.Should().Be(before.Version + 4, "each change raised the concurrency token");
        var claim = await s.Factory.WithScopeAsync(async sp => WorkspacesClaimBuilder.Serialize(
            await sp.GetRequiredService<WorkspacesClaimBuilder>().BuildAsync(await owner.AccountIdAsync(), default)));
        claim.Should().NotContain("agt_").And.NotContain("Scout");
    }
}
