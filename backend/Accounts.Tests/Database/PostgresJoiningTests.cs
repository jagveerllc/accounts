using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Accounts.Application.ClaimSync;
using Accounts.Application.Joining;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Database;

/// <summary>Joining a Team by email domain and invite link on PostgreSQL. Needs <c>ACCOUNTS_TEST_POSTGRES</c>.</summary>
public class PostgresJoiningTests
{
    [PostgresFact]
    public async Task A_join_in_progress_respects_a_link_renewal_or_revocation()
    {
        await using var database = TemporaryDatabase.Create();
        var reads = new AfterLinkRead();
        await using var factory = new AccountsApiFactory(postgresConnectionString: database.ConnectionString,
            configureServices: services => services.ConfigureDbContext<AccountsDbContext>(options => options.AddInterceptors(reads)));
        var owner = new TestUser(factory, "Owner");
        var joiner = new TestUser(factory, "Bob");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var links = $"/api/workspaces/{team}/invite-links";
        foreach (var renew in new[] { true, false })
        {
            var created = await owner.Client.PostJsonAsync(links, new { maxUses = 1 }, HttpStatusCode.Created);
            var link = $"{links}/{created.GetProperty("link").Str("id")}";
            var token = new Uri(created.Str("url")).AbsolutePath["/join/".Length..];
            reads.Once = async () =>
            {
                if (renew)
                    await owner.Client.PostJsonAsync(link + "/renew", new { maxUses = 1 }, HttpStatusCode.OK);
                else
                    await owner.Client.DeleteAsync(link, HttpStatusCode.NoContent);
            };
            var response = await joiner.Client.PostJsonAsync("/api/invite-links/join", new { token },
                renew ? HttpStatusCode.NotFound : HttpStatusCode.Conflict);
            response.Code().Should().Be(renew ? "invite-link-not-found" : "invite-link-revoked");
        }
        (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/members")).GetArrayLength().Should().Be(1);
    }

    private sealed class AfterLinkRead : DbCommandInterceptor
    {
        public Func<Task>? Once { get; set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (Once is { } action && eventData.CommandSource == CommandSource.LinqQuery && command.CommandText.Contains("InviteLinks"))
            {
                Once = null;
                await action();
            }
            return result;
        }
    }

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
    public async Task WhoeverComesInSeveralWaysAtOnceStaysWithinWhatOnePersonMayHave()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(
            postgresConnectionString: database.ConnectionString, configureServices: AccountsApiFactory.FreeMemberLimit(20));
        var ada = new TestUser(factory, "Ada", email: "ada@acme.com");
        var adaId = await ada.AccountIdAsync();
        var teams = new List<(TestUser Owner, string Url)>();
        foreach (var name in new[] { "Bob", "Cleo", "Dan", "Eve" })
        {
            var owner = new TestUser(factory, name, email: $"{name.ToLowerInvariant()}@acme.com");
            teams.Add((owner, $"/api/workspaces/{(await owner.CreateTeamAsync(name + "s", name.ToLowerInvariant() + "s")).Str("id")}"));
        }
        static async Task<int> SucceededAsync(params Task<HttpResponseMessage>[] requests)
        {
            var answers = await Task.WhenAll(requests);
            answers.Should().OnlyContain(a => a.IsSuccessStatusCode || a.StatusCode == HttpStatusCode.Conflict);
            return answers.Count(a => a.IsSuccessStatusCode);
        }

        // Ada owns two Teams on Free and may own one more. Five ways to get it, at the same time.
        await ada.CreateTeamAsync("One", "one");
        await ada.CreateTeamAsync("Two", "two");
        foreach (var (owner, url) in teams.Take(3))
            await owner.AddMemberAsync(url.Split('/')[^1], ada, "admin");
        var ownership = await teams[3].Owner.InviteAsync(teams[3].Url.Split('/')[^1], ada.Email, "owner");
        (await SucceededAsync(
            teams[0].Owner.Client.PatchAsJsonAsync($"{teams[0].Url}/members/{adaId}", new { role = "owner" }),
            teams[1].Owner.Client.PatchAsJsonAsync($"{teams[1].Url}/members/{adaId}", new { role = "owner" }),
            teams[2].Owner.Client.PostAsJsonAsync($"{teams[2].Url}/transfer-ownership", new { accountId = adaId }),
            ada.Client.PostAsJsonAsync("/api/invitations/accept", new { token = TestUser.TokenFrom(ownership.Str("acceptUrl")) }),
            ada.Client.PostAsJsonAsync("/api/workspaces", new { name = "Three", slug = "three" }))).Should().Be(1);
        (await database.ScalarAsync($"""SELECT count(*) FROM "WorkspaceMembers" m JOIN "Workspaces" w ON w."Id" = m."WorkspaceId" WHERE m."AccountId" = '{adaId}' AND m."Role" = 'Owner' AND w."Kind" = 'Team'"""))
            .Should().Be(3);

        // Finn is in as many workspaces as the apps learn of, but one. Three Teams let them in, at the same time. Not the third one: its Owner
        // isn't one any more if they gave it to Ada first.
        var finn = new TestUser(factory, "Finn", email: "finn@acme.com");
        await finn.HasOldTeamsAsync(WorkspacesClaimBuilder.MaxWorkspaces - 2);
        var invitation = await teams[0].Owner.InviteAsync(teams[0].Url.Split('/')[^1], finn.Email);
        var link = await teams[1].Owner.Client.PostJsonAsync(teams[1].Url + "/invite-links", new { maxUses = 3 }, HttpStatusCode.Created);
        await teams[3].Owner.Client.PostJsonAsync(teams[3].Url + "/email-domains", new { domain = "acme.com" }, HttpStatusCode.Created);
        (await SucceededAsync(
            finn.Client.PostAsJsonAsync("/api/invitations/accept", new { token = TestUser.TokenFrom(invitation.Str("acceptUrl")) }),
            finn.Client.PostAsJsonAsync("/api/invite-links/join", new { token = new Uri(link.Str("url")).AbsolutePath["/join/".Length..] }),
            finn.Client.PostAsync($"/api/joinable-teams/{teams[3].Url.Split('/')[^1]}/join", null))).Should().Be(1);
    }

    [PostgresFact]
    public async Task WhoeverWaitsForAnotherChangeOfAnAccountGoesByWhatItLeft()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(
            postgresConnectionString: database.ConnectionString, configureServices: AccountsApiFactory.FreeMemberLimit(20));
        var (owner, ada) = (new TestUser(factory, "Owner"), new TestUser(factory, "Ada"));
        var adaId = await ada.AccountIdAsync();
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, ada);
        await ada.CreateTeamAsync("One");
        await ada.CreateTeamAsync("Two");
        const string locked = """SELECT 1 FROM "Accounts" WHERE "Id" = @id FOR UPDATE; """;
        var member = $"/api/workspaces/{team}/members/{adaId}";

        // The first of two clicks makes her an Owner, and with that she has as many Teams as she can. The second one changes nothing.
        (await database.WhileItWaitsAsync("Accounts", adaId,
            locked + """UPDATE "WorkspaceMembers" SET "Role" = 'Owner' WHERE "AccountId" = @id AND "Role" = 'Member'""",
            () => owner.Client.PatchJsonAsync(member, new { role = "owner" }, HttpStatusCode.OK))).Str("role").Should().Be("owner");

        // The same for someone who joins with the last workspace they can have.
        var finn = new TestUser(factory, "Finn");
        var finnId = await finn.AccountIdAsync();
        await finn.HasOldTeamsAsync(WorkspacesClaimBuilder.MaxWorkspaces - 2);
        var link = await owner.Client.PostJsonAsync($"/api/workspaces/{team}/invite-links", new { maxUses = 3 }, HttpStatusCode.Created);
        var joined = await database.WhileItWaitsAsync("Accounts", finnId,
            locked + $"""INSERT INTO "WorkspaceMembers" SELECT (jsonb_populate_record(m, jsonb_build_object('AccountId', @id, 'Role', 'Member'))).* FROM "WorkspaceMembers" m WHERE m."WorkspaceId" = '{team}' AND m."AccountId" = '{adaId}'""",
            () => finn.Client.PostJsonAsync("/api/invite-links/join", new { token = new Uri(link.Str("url")).AbsolutePath["/join/".Length..] }, HttpStatusCode.OK));
        joined.Str("id").Should().Be(team);

        // She deletes her account meanwhile. That is no news about the account of the Owner who asks.
        const string deleted = """DELETE FROM "WorkspaceMembers" WHERE "AccountId" = @id; UPDATE "Accounts" SET "DeletedAt" = now() WHERE "Id" = @id""";
        (await database.WhileItWaitsAsync("Accounts", adaId, locked + deleted,
            () => owner.Client.PatchJsonAsync(member, new { role = "owner" }, HttpStatusCode.NotFound))).Code().Should().Be("member-not-found");
        (await database.WhileItWaitsAsync("Accounts", finnId, locked + deleted,
            () => owner.Client.PostJsonAsync($"/api/workspaces/{team}/transfer-ownership", new { accountId = finnId }, HttpStatusCode.NotFound)))
            .Code().Should().Be("member-not-found");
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
