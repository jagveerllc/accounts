using System.Net;
using System.Text.Json;
using Accounts.Domain.Workspaces;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

/// <summary>
/// The account center changes and removes the products' agents (<c>/api/workspaces/{ref}/agents/{id}</c>) with the
/// workspace service API's rules: Owners and Admins only, a raise to Member needs <c>agent_members</c> and a seat,
/// lowering, renaming and removing always work.
/// </summary>
public class AccountCenterAgentTests
{
    private static HttpClient Caxadia(AccountsApiFactory factory) =>
        factory.ClientFor(TestTokens.Service("caxadia-service"));

    /// <summary>A Team on Caxadia's Team tier with <paramref name="seats"/> paid seats.</summary>
    private static async Task<(string Team, FakeStripe.FakeSubscription Subscription)> CaxadiaTeamAsync(
        BillingSetup s, TestUser owner, int seats)
    {
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "caxadia", "team", seats: seats);
        return (team, subscription);
    }

    /// <summary>Caxadia adds an agent on behalf of <paramref name="actor"/>; its ID.</summary>
    private static async Task<string> AddAgentAsync(
        AccountsApiFactory factory, string team, TestUser actor, string agentRef, string role = "member", string? name = null) =>
        (await Caxadia(factory).PostJsonAsync($"/v1/workspaces/{team}/agents",
            new { product = "caxadia", actorSub = actor.Sub, agentRef, name = name ?? $"Agent {agentRef}", role },
            HttpStatusCode.Created)).GetProperty("agent").Str("agentId");

    private static Task<JsonElement> PatchAsync(TestUser user, string team, string agent, object body, HttpStatusCode expected) =>
        user.Client.PatchJsonAsync($"/api/workspaces/{team}/agents/{agent}", body, expected);

    private static Task<JsonElement> RemoveAsync(TestUser user, string team, string agent, HttpStatusCode expected) =>
        user.Client.DeleteAsync($"/api/workspaces/{team}/agents/{agent}", expected);

    private static async Task<JsonElement[]> AgentsAsync(TestUser user, string team) =>
        (await user.Client.GetJsonAsync($"/api/workspaces/{team}/agents")).EnumerateArray().ToArray();

    [Fact]
    public async Task OwnersAndAdmins_ChangeAndRemoveAgents_MembersAndViewersCant_AndOutsidersSeeNoTeam()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var admin = new TestUser(s.Factory, "Admin");
        var member = new TestUser(s.Factory, "Member");
        var viewer = new TestUser(s.Factory, "Viewer");
        var outsider = new TestUser(s.Factory, "Outsider");
        await outsider.MeAsync();
        var (team, _) = await CaxadiaTeamAsync(s, owner, seats: 5);
        await owner.AddMemberAsync(team, admin, "admin");
        await owner.AddMemberAsync(team, member, "member");
        await owner.AddMemberAsync(team, viewer, "viewer");
        var scout = await AddAgentAsync(s.Factory, team, owner, "scout", name: "Scout");
        var helper = await AddAgentAsync(s.Factory, team, admin, "helper", role: "viewer", name: "Helper");
        const string nowhere = "ws_01jbx3w2k0nowhere000000000";

        // Members and Viewers may list agents but not change or remove them.
        foreach (var refused in new[] { member, viewer })
        {
            (await PatchAsync(refused, team, scout, new { name = "x" }, HttpStatusCode.Forbidden)).Code().Should().Be("role-not-allowed");
            (await PatchAsync(refused, team, scout, new { role = "viewer" }, HttpStatusCode.Forbidden)).Code().Should().Be("role-not-allowed");
            (await RemoveAsync(refused, team, scout, HttpStatusCode.Forbidden)).Code().Should().Be("role-not-allowed");
            (await RemoveAsync(refused, team, "agt_01jbx3w2k0nowhere000000000", HttpStatusCode.Forbidden)).Code()
                .Should().Be("role-not-allowed", "the role is checked before the agent is looked up");
            (await AgentsAsync(refused, team)).Should().HaveCount(2);
        }

        // Someone outside the team gets what they'd get for a team that doesn't exist, by ID or by slug.
        foreach (var path in new[] { team, "acme" })
        {
            (await PatchAsync(outsider, path, scout, new { name = "x" }, HttpStatusCode.NotFound)).Code().Should().Be("workspace-not-found");
            (await RemoveAsync(outsider, path, scout, HttpStatusCode.NotFound)).Code().Should().Be("workspace-not-found");
        }
        (await PatchAsync(outsider, nowhere, scout, new { name = "x" }, HttpStatusCode.NotFound)).Code().Should().Be("workspace-not-found");
        (await RemoveAsync(outsider, nowhere, scout, HttpStatusCode.NotFound)).Code().Should().Be("workspace-not-found");
        (await AgentsAsync(owner, team)).Select(a => a.Str("name")).Should().Equal("Scout", "Helper");

        // An Admin and an Owner may, by ID or slug. The answer is the agent as the list shows it.
        var renamed = await PatchAsync(admin, "acme", scout, new { name = "  Scout 2  " }, HttpStatusCode.OK);
        renamed.Str("id").Should().Be(scout);
        renamed.Str("name").Should().Be("Scout 2");
        renamed.Str("role").Should().Be("member");
        renamed.GetProperty("billable").GetBoolean().Should().BeTrue();
        renamed.Str("product").Should().Be("caxadia");
        renamed.Str("productName").Should().Be("Caxadia");
        renamed.Str("createdByName").Should().Be("Owner");
        renamed.Str("createdByEmail").Should().Be("owner@example.com");
        var lowered = await PatchAsync(owner, team, scout.ToUpperInvariant(), new { role = "viewer" }, HttpStatusCode.OK);
        lowered.Str("role").Should().Be("viewer");
        lowered.GetProperty("billable").GetBoolean().Should().BeFalse();
        (await PatchAsync(admin, team, helper, new { role = "Member", name = "Helper 2" }, HttpStatusCode.OK)).Str("role").Should().Be("member");

        await RemoveAsync(admin, team, scout, HttpStatusCode.NoContent);
        await RemoveAsync(owner, "acme", helper, HttpStatusCode.NoContent);
        (await AgentsAsync(owner, team)).Should().BeEmpty();
        (await Caxadia(s.Factory).GetJsonAsync($"/v1/workspaces/{team}?product=caxadia")).GetProperty("agents").GetArrayLength()
            .Should().Be(0, "the product reads the removal on its next pull");
    }

    [Fact]
    public async Task RaisingToMember_NeedsAFreeSeat_AndLoweringFreesOne()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var (team, _) = await CaxadiaTeamAsync(s, owner, seats: 2);
        var member = await AddAgentAsync(s.Factory, team, owner, "m");
        var viewer = await AddAgentAsync(s.Factory, team, owner, "v", role: "viewer");

        // The owner and the Member agent take both seats.
        var full = await PatchAsync(owner, team, viewer, new { role = "member" }, HttpStatusCode.Conflict);
        full.Code().Should().Be("seat-limit");
        full.Str("workspaceId").Should().Be(team);
        full.GetProperty("links").Str("manageWorkspace").Should().Be($"{AccountsApiFactory.PublicUrl}/w/{team}/members");
        (await PatchAsync(owner, team, viewer, new { role = "viewer", name = "Same seat" }, HttpStatusCode.OK))
            .Str("name").Should().Be("Same seat", "keeping the role needs no seat");

        await PatchAsync(owner, team, member, new { role = "viewer" }, HttpStatusCode.OK);
        (await PatchAsync(owner, team, viewer, new { role = "member" }, HttpStatusCode.OK)).GetProperty("billable").GetBoolean().Should().BeTrue();
        var entitlements = await owner.Client.GetJsonAsync($"/api/workspaces/{team}/entitlements");
        entitlements.GetProperty("seats").GetProperty("count").GetInt32().Should().Be(2);
        entitlements.GetProperty("members").GetProperty("count").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task AfterADowngrade_AgentsCanBeLoweredRenamedAndRemoved_ButNotRaised()
    {
        await using var s = BillingSetup.Create(services: AccountsApiFactory.NoFreeAgents);
        var owner = new TestUser(s.Factory, "Owner");
        var (team, subscription) = await CaxadiaTeamAsync(s, owner, seats: 5);
        var member = await AddAgentAsync(s.Factory, team, owner, "m");
        var viewer = await AddAgentAsync(s.Factory, team, owner, "v", role: "viewer");

        subscription.Status = "canceled";
        await s.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(subscription));

        var refused = await PatchAsync(owner, team, viewer, new { role = "member" }, HttpStatusCode.PaymentRequired);
        refused.Code().Should().Be("feature-not-included");
        refused.Str("feature").Should().Be("agent_members");
        refused.Str("product").Should().Be("caxadia");
        refused.GetProperty("links").Str("upgrade").Should().Be($"{AccountsApiFactory.PublicUrl}/w/{team}/billing?product=caxadia");
        (await PatchAsync(owner, team, viewer, new { role = "member", name = "Renamed" }, HttpStatusCode.PaymentRequired))
            .Code().Should().Be("feature-not-included", "a refused change changes nothing");
        (await AgentsAsync(owner, team)).Single(a => a.Str("id") == viewer).Str("name").Should().Be("Agent v");

        (await PatchAsync(owner, team, member, new { role = "viewer" }, HttpStatusCode.OK)).Str("role").Should().Be("viewer");
        (await PatchAsync(owner, team, member, new { name = "Renamed" }, HttpStatusCode.OK)).Str("name").Should().Be("Renamed");
        await RemoveAsync(owner, team, viewer, HttpStatusCode.NoContent);
        (await AgentsAsync(owner, team)).Select(a => a.Str("name")).Should().Equal("Renamed");
    }

    [Fact]
    public async Task Refusals_AndRemovalIsIdempotent()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var (team, _) = await CaxadiaTeamAsync(s, owner, seats: 3);
        var agent = await AddAgentAsync(s.Factory, team, owner, "a");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");

        foreach (var role in new[] { "owner", "admin", "boss", "" })
            (await PatchAsync(owner, team, agent, new { role }, HttpStatusCode.BadRequest)).Code()
                .Should().Be("invalid-role", "'{0}' isn't an agent role", role);
        (await PatchAsync(owner, team, agent, new { }, HttpStatusCode.BadRequest)).Code().Should().Be("validation");
        (await PatchAsync(owner, team, agent, new { name = " " }, HttpStatusCode.BadRequest)).Code().Should().Be("invalid-name");
        (await PatchAsync(owner, team, agent, new { name = new string('x', 101) }, HttpStatusCode.BadRequest)).Code().Should().Be("invalid-name");
        (await PatchAsync(owner, team, "agt_01jbx3w2k0nowhere000000000", new { role = "viewer" }, HttpStatusCode.NotFound))
            .Code().Should().Be("agent-not-found");
        (await PatchAsync(owner, personal, agent, new { role = "viewer" }, HttpStatusCode.Conflict)).Code().Should().Be("team-only");
        (await RemoveAsync(owner, personal, agent, HttpStatusCode.Conflict)).Code().Should().Be("team-only");

        await RemoveAsync(owner, team, agent, HttpStatusCode.NoContent);
        await RemoveAsync(owner, team, agent, HttpStatusCode.NoContent);
        await RemoveAsync(owner, team, "agt_01jbx3w2k0nowhere000000000", HttpStatusCode.NoContent);
        (await PatchAsync(owner, team, agent, new { role = "viewer" }, HttpStatusCode.NotFound)).Code().Should().Be("agent-not-found");

        // A deleted team is gone for its members too.
        var other = (await owner.CreateTeamAsync("Other", "other")).Str("id");
        await owner.Client.DeleteAsync($"/api/workspaces/{other}", HttpStatusCode.NoContent);
        (await RemoveAsync(owner, other, agent, HttpStatusCode.NotFound)).Code().Should().Be("workspace-not-found");
    }

    [Fact]
    public async Task AnyProductsAgent_IsManagedHere_WithItsOwnProductsFeatureGate()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var (team, _) = await CaxadiaTeamAsync(s, owner, seats: 5);
        // Chaox has no agent members in the catalog; an agent of it can only come from before, so add one directly.
        var chaoxAgent = await s.Factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var workspace = await db.Workspaces.Include(w => w.Members).SingleAsync(w => w.Id == team);
            var agent = workspace.AddAgent(workspace.Members.Single().AccountId, "chaox", "c1", "Chaox agent",
                WorkspaceRole.Viewer, owner.Sub, MembershipCaps.None, DateTime.UtcNow);
            await db.SaveChangesAsync();
            return agent.Id;
        });

        (await AgentsAsync(owner, team)).Single().Str("productName").Should().Be("Chaox");
        (await PatchAsync(owner, team, chaoxAgent, new { role = "member" }, HttpStatusCode.PaymentRequired)).Str("product")
            .Should().Be("chaox", "the gate is the agent's own product's, not Caxadia's Team tier");
        (await PatchAsync(owner, team, chaoxAgent, new { name = "Renamed" }, HttpStatusCode.OK)).Str("name").Should().Be("Renamed");
        await RemoveAsync(owner, team, chaoxAgent, HttpStatusCode.NoContent);
        (await AgentsAsync(owner, team)).Should().BeEmpty();
    }

    [Fact]
    public async Task TheCreator_IsShownWhileStillAMember()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var admin = new TestUser(s.Factory, "Admin");
        var nameless = new TestUser(s.Factory, "", email: "nameless@example.com");
        var (team, _) = await CaxadiaTeamAsync(s, owner, seats: 5);
        await owner.AddMemberAsync(team, admin, "admin");
        await owner.AddMemberAsync(team, nameless, "admin");
        await AddAgentAsync(s.Factory, team, admin, "a", name: "By admin");
        await AddAgentAsync(s.Factory, team, nameless, "n", name: "By nameless");

        var agents = await AgentsAsync(owner, team);
        agents[0].Str("createdByName").Should().Be("Admin");
        agents[0].Str("createdByEmail").Should().Be("admin@example.com");
        agents[1].Str("createdByEmail").Should().Be("nameless@example.com", "the account center shows the email when there's no name");

        await owner.Client.DeleteAsync($"/api/workspaces/{team}/members/{await admin.AccountIdAsync()}", HttpStatusCode.NoContent);
        var after = (await AgentsAsync(owner, team)).Single(a => a.Str("name") == "By admin");
        after.Str("createdByName").Should().BeEmpty("a former member isn't shown to the team");
        after.Str("createdByEmail").Should().BeEmpty();
        after.TryGetProperty("createdBySub", out _).Should().BeFalse("the creator's subject links them across products; nobody in the team sees it");
        agents.Should().OnlyContain(a => !a.GetRawText().Contains(admin.Sub) && !a.GetRawText().Contains(nameless.Sub));
    }

    [Fact]
    public async Task AgentChanges_HereNeverTouchTheClaim()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var (team, _) = await CaxadiaTeamAsync(s, owner, seats: 3);
        var agent = await AddAgentAsync(s.Factory, team, owner, "a");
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

        await PatchAsync(owner, team, agent, new { role = "viewer", name = "B" }, HttpStatusCode.OK);
        await PatchAsync(owner, team, agent, new { role = "member" }, HttpStatusCode.OK);
        await RemoveAsync(owner, team, agent, HttpStatusCode.NoContent);

        var after = await SnapshotAsync();
        after.Queued.Should().Be(0, "agents are in nobody's claim");
        after.Revision.Should().Be(before.Revision);
        after.Version.Should().Be(before.Version + 3, "each change raised the concurrency token");
    }
}
