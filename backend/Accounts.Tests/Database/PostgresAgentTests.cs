using System.Net;
using System.Net.Http.Json;
using Accounts.Tests.TestSupport;
using FluentAssertions;

namespace Accounts.Tests.Database;

/// <summary>
/// Concurrent agent writes on PostgreSQL: every one checks and changes the counts under the workspace's concurrency
/// token, so parallel requests can never take more seats or members than the plan has. Needs
/// <c>ACCOUNTS_TEST_POSTGRES</c>.
/// </summary>
public class PostgresAgentTests
{
    private static HttpClient Caxadia(AccountsApiFactory factory) =>
        factory.ClientFor(TestTokens.Service("caxadia-service"));

    private static Task<HttpResponseMessage> CreateAsync(HttpClient caxadia, string team, string actorSub, string agentRef, string role) =>
        caxadia.PostAsync($"/v1/workspaces/{team}/agents",
            JsonContent.Create(new { product = "caxadia", actorSub, agentRef, name = $"Agent {agentRef}", role }));

    private static async Task<IReadOnlyList<(HttpStatusCode Status, string? Code)>> OutcomesAsync(IEnumerable<Task<HttpResponseMessage>> requests)
    {
        var outcomes = new List<(HttpStatusCode, string?)>();
        foreach (var response in await Task.WhenAll(requests))
        {
            var body = await response.Content.ReadAsStringAsync();
            var code = response.IsSuccessStatusCode || string.IsNullOrEmpty(body)
                ? null
                : System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("code").GetString();
            outcomes.Add((response.StatusCode, code));
        }
        return outcomes;
    }

    private static async Task<string> CaxadiaTeamAsync(BillingSetup s, TestUser owner, int seats)
    {
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await s.SubscribeAsync(owner, team, "caxadia", "team", seats: seats);
        return team;
    }

    [PostgresFact]
    public async Task ParallelCreates_NeverTakeMoreSeatsThanArePaid()
    {
        await using var database = TemporaryDatabase.Create();
        await using var s = BillingSetup.Create(postgresConnectionString: database.ConnectionString);
        var owner = new TestUser(s.Factory, "Owner");
        var team = await CaxadiaTeamAsync(s, owner, seats: 3);
        var caxadia = Caxadia(s.Factory);

        // The owner takes one of three seats: ten Member agents race for the other two.
        var outcomes = await OutcomesAsync(Enumerable.Range(0, 10).Select(i => CreateAsync(caxadia, team, owner.Sub, $"m{i}", "member")));

        outcomes.Count(o => o.Status == HttpStatusCode.Created).Should().Be(2);
        outcomes.Where(o => o.Status != HttpStatusCode.Created).Should().OnlyContain(o => o.Status == HttpStatusCode.Conflict && o.Code == "seat-limit",
            "a lost race is retried from fresh state, never answered busy or saved past the cap");
        (await database.ScalarAsync($"SELECT count(*) FROM \"WorkspaceAgents\" WHERE \"WorkspaceId\" = '{team}' AND \"Role\" = 'Member'"))
            .Should().Be(2);
        var state = await caxadia.GetJsonAsync($"/v1/workspaces/{team}?product=caxadia");
        state.GetProperty("seats").GetProperty("used").GetInt32().Should().Be(3);
    }

    [PostgresFact]
    public async Task ParallelCreates_NeverExceedTheMembersLimit()
    {
        await using var database = TemporaryDatabase.Create();
        await using var s = BillingSetup.Create(postgresConnectionString: database.ConnectionString,
            services: AccountsApiFactory.Catalog(c => c.Products["caxadia"].Tiers["team"].Limits!["members"] = 4));
        var owner = new TestUser(s.Factory, "Owner");
        var team = await CaxadiaTeamAsync(s, owner, seats: 1);
        var caxadia = Caxadia(s.Factory);

        // Viewer agents take no seat but count as members: three fit beside the owner.
        var outcomes = await OutcomesAsync(Enumerable.Range(0, 10).Select(i => CreateAsync(caxadia, team, owner.Sub, $"v{i}", "viewer")));

        outcomes.Count(o => o.Status == HttpStatusCode.Created).Should().Be(3);
        outcomes.Where(o => o.Status != HttpStatusCode.Created).Should().OnlyContain(o => o.Status == HttpStatusCode.Conflict && o.Code == "member-limit");
        (await database.ScalarAsync($"SELECT count(*) FROM \"WorkspaceAgents\" WHERE \"WorkspaceId\" = '{team}'")).Should().Be(3);
    }

    [PostgresFact]
    public async Task ParallelCreates_OfOneAgentRef_MakeOneAgent()
    {
        await using var database = TemporaryDatabase.Create();
        await using var s = BillingSetup.Create(postgresConnectionString: database.ConnectionString);
        var owner = new TestUser(s.Factory, "Owner");
        var team = await CaxadiaTeamAsync(s, owner, seats: 5);
        var caxadia = Caxadia(s.Factory);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => CreateAsync(caxadia, team, owner.Sub, "same", "member")));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(1);
        responses.Where(r => r.StatusCode != HttpStatusCode.Created).Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK,
            "a create that lost to the same agentRef answers the existing agent");
        var ids = new HashSet<string>();
        foreach (var response in responses)
            ids.Add((await ApiExtensions.ReadAsync(response, response.StatusCode)).GetProperty("agent").Str("agentId"));
        ids.Should().ContainSingle();
        (await database.ScalarAsync($"SELECT count(*) FROM \"WorkspaceAgents\" WHERE \"WorkspaceId\" = '{team}'")).Should().Be(1);
    }

    [PostgresFact]
    public async Task APersonAndAgents_RacingForTheLastSeat_OnlyOneGetsIt()
    {
        await using var database = TemporaryDatabase.Create();
        await using var s = BillingSetup.Create(postgresConnectionString: database.ConnectionString);
        var owner = new TestUser(s.Factory, "Owner");
        var bob = new TestUser(s.Factory, "Bob");
        var team = await CaxadiaTeamAsync(s, owner, seats: 2);
        var invitation = await owner.InviteAsync(team, bob.Email, "member");
        await bob.MeAsync();
        var caxadia = Caxadia(s.Factory);

        var accept = bob.Client.PostAsJsonAsync("/api/invitations/accept", new { token = TestUser.TokenFrom(invitation.Str("acceptUrl")) });
        var agents = Enumerable.Range(0, 4).Select(i => CreateAsync(caxadia, team, owner.Sub, $"a{i}", "member"));
        var responses = await Task.WhenAll(agents.Prepend(accept));

        responses.Count(r => r.IsSuccessStatusCode).Should().Be(1, "one seat was free");
        responses.Where(r => !r.IsSuccessStatusCode).Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Conflict);
        var state = await caxadia.GetJsonAsync($"/v1/workspaces/{team}?product=caxadia");
        state.GetProperty("seats").GetProperty("used").GetInt32().Should().Be(2);
        (await database.ScalarAsync(
            $"SELECT (SELECT count(*) FROM \"WorkspaceMembers\" WHERE \"WorkspaceId\" = '{team}' AND \"Role\" <> 'Viewer') + " +
            $"(SELECT count(*) FROM \"WorkspaceAgents\" WHERE \"WorkspaceId\" = '{team}' AND \"Role\" <> 'Viewer')")).Should().Be(2);
    }

    [PostgresFact]
    public async Task AnAccountCenterRaise_AndProductCreates_RacingForTheLastSeat_OnlyOneGetsIt()
    {
        await using var database = TemporaryDatabase.Create();
        await using var s = BillingSetup.Create(postgresConnectionString: database.ConnectionString);
        var owner = new TestUser(s.Factory, "Owner");
        var team = await CaxadiaTeamAsync(s, owner, seats: 2);
        var caxadia = Caxadia(s.Factory);
        var created = await CreateAsync(caxadia, team, owner.Sub, "viewer", "viewer");
        var viewer = (await ApiExtensions.ReadAsync(created, HttpStatusCode.Created)).GetProperty("agent").Str("agentId");

        // The owner takes one of two seats: the owner raising the Viewer agent races Caxadia adding Member agents.
        var raise = owner.Client.PatchAsJsonAsync($"/api/workspaces/{team}/agents/{viewer}", new { role = "member" });
        var creates = Enumerable.Range(0, 4).Select(i => CreateAsync(caxadia, team, owner.Sub, $"m{i}", "member"));
        var outcomes = await OutcomesAsync(creates.Prepend(raise));

        outcomes.Count(o => o.Status is HttpStatusCode.OK or HttpStatusCode.Created).Should().Be(1, "one seat was free");
        outcomes.Where(o => o.Status is not (HttpStatusCode.OK or HttpStatusCode.Created))
            .Should().OnlyContain(o => o.Status == HttpStatusCode.Conflict && o.Code == "seat-limit");
        var state = await caxadia.GetJsonAsync($"/v1/workspaces/{team}?product=caxadia");
        state.GetProperty("seats").GetProperty("used").GetInt32().Should().Be(2);
        (await database.ScalarAsync(
            $"SELECT (SELECT count(*) FROM \"WorkspaceMembers\" WHERE \"WorkspaceId\" = '{team}' AND \"Role\" <> 'Viewer') + " +
            $"(SELECT count(*) FROM \"WorkspaceAgents\" WHERE \"WorkspaceId\" = '{team}' AND \"Role\" <> 'Viewer')")).Should().Be(2);
    }
}
