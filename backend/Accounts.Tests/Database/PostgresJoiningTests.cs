using System.Net;
using System.Net.Http.Json;
using Accounts.Application.Joining;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Database;

/// <summary>Joining a Team by email domain and invite link on PostgreSQL. Needs <c>ACCOUNTS_TEST_POSTGRES</c>.</summary>
public class PostgresJoiningTests
{
    [PostgresFact]
    public async Task DomainsLinksAndPruning_OnPostgres()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(
            postgresConnectionString: database.ConnectionString, configureServices: AccountsApiFactory.FreeMemberLimit(20));
        var owner = new TestUser(factory, "Owner", email: "owner@acme.com");
        var bob = new TestUser(factory, "Bob", email: "bob@acme.com");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/email-domains", new { domain = "acme.com" }, HttpStatusCode.Created);

        var joinable = await bob.Client.GetJsonAsync("/api/joinable-teams");
        joinable.GetArrayLength().Should().Be(1);
        joinable[0].GetProperty("memberCount").GetInt32().Should().Be(1);
        await bob.Client.PostJsonAsync($"/api/joinable-teams/{team}/join", null, HttpStatusCode.OK);
        (await bob.Client.GetJsonAsync("/api/joinable-teams")).GetArrayLength().Should().Be(0);

        // Eight people race for a link's last three uses: exactly three get in.
        var link = await owner.Client.PostJsonAsync($"/api/workspaces/{team}/invite-links", new { maxUses = 3 }, HttpStatusCode.Created);
        var token = new Uri(link.Str("url")).AbsolutePath["/join/".Length..];
        var people = Enumerable.Range(0, 8).Select(i => new TestUser(factory, $"Racer{i}")).ToList();
        var responses = await Task.WhenAll(people.Select(p => p.Client.PostAsJsonAsync("/api/invite-links/join", new { token })));
        responses.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(3);
        responses.Where(r => r.StatusCode != HttpStatusCode.OK).Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Conflict);
        (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/members")).GetArrayLength().Should().Be(5);
        (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/invite-links"))[0].Str("status").Should().Be("usedUp");

        factory.Time.Advance(TimeSpan.FromDays(98));
        (await factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new PruneEndedInvitationsCommand())))
            .Should().Be(1, "the link was used up 98 days ago (and expired 91 days ago)");
        (await database.ScalarAsync("SELECT count(*) FROM \"InviteLinks\"")).Should().Be(0);
    }

    [PostgresFact]
    public async Task ConcurrentInvitationsToOneAddressCreateOnePendingInvitation()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(postgresConnectionString: database.ConnectionString);
        var owner = new TestUser(factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            owner.Client.PostAsJsonAsync($"/api/workspaces/{team}/invitations", new { email = "new@example.com", role = "member" })));
        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(1);
        responses.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(3);
        (await database.ScalarAsync("SELECT count(*) FROM \"Invitations\"")).Should().Be(1);
    }
}
