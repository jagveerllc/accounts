using System.Net;
using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Joining;
using Accounts.Domain.Invitations;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

/// <summary>Joining a Team without an invitation per person: allowed email domains and invite links (saas-design.md 12.4).</summary>
public class JoiningTests
{
    private static async Task<List<string>> ActionsAsync(TestUser user, string team) =>
        (await user.Client.GetJsonAsync($"/api/workspaces/{team}/activity")).GetProperty("items").EnumerateArray()
        .Select(e => $"{e.Str("action")} {(e.GetProperty("subject").ValueKind == JsonValueKind.Null ? "-" : e.Str("subject"))} " +
                     $"{(e.GetProperty("to").ValueKind == JsonValueKind.Null ? "-" : e.Str("to"))}")
        .ToList();

    private static async Task<List<JsonElement>> JoinableAsync(TestUser user) =>
        (await user.Client.GetJsonAsync("/api/joinable-teams")).EnumerateArray().ToList();

    private static Task<JsonElement> AddDomainAsync(TestUser user, string team, string domain, HttpStatusCode expected = HttpStatusCode.Created) =>
        user.Client.PostJsonAsync($"/api/workspaces/{team}/email-domains", new { domain }, expected);

    private static Task<JsonElement> CreateLinkAsync(
        TestUser user, string team, object? body = null, HttpStatusCode expected = HttpStatusCode.Created) =>
        user.Client.PostJsonAsync($"/api/workspaces/{team}/invite-links", body ?? new { }, expected);

    private static string TokenOf(string url) => Uri.UnescapeDataString(new Uri(url).AbsolutePath["/join/".Length..]);

    private static Task<JsonElement> JoinByLinkAsync(TestUser user, string url, HttpStatusCode expected = HttpStatusCode.OK) =>
        user.Client.PostJsonAsync("/api/invite-links/join", new { token = TokenOf(url) }, expected);

    [Fact]
    public async Task AnOwner_AllowsTheirOwnDomain_AndPeopleOnItFindAndJoinTheTeam()
    {
        await using var factory = new AccountsApiFactory(configureServices: AccountsApiFactory.FreeMemberLimit(10));
        var owner = new TestUser(factory, "Owner", email: "owner@acme.com");
        var bob = new TestUser(factory, "Bob", email: "bob@ACME.com");
        var unverified = new TestUser(factory, "Carol", email: "carol@acme.com", emailVerified: false);
        var outsider = new TestUser(factory, "Dave", email: "dave@other.com");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        (await owner.Client.GetJsonAsync($"/api/workspaces/{team}")).GetProperty("permissions")
            .GetProperty("canManageEmailDomains").GetBoolean().Should().BeTrue();

        var added = await AddDomainAsync(owner, team, " @Acme.COM. ");
        added.Str("domain").Should().Be("acme.com");
        added.Str("addedBy").Should().Be("Owner");
        (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/email-domains"))[0].Str("domain").Should().Be("acme.com");

        var joinable = await JoinableAsync(bob);
        joinable.Should().ContainSingle();
        joinable[0].Str("id").Should().Be(team);
        joinable[0].Str("name").Should().Be("Acme");
        joinable[0].Str("domain").Should().Be("acme.com");
        joinable[0].GetProperty("memberCount").GetInt32().Should().Be(1);
        (await JoinableAsync(unverified)).Should().BeEmpty("only a verified email counts");
        (await JoinableAsync(outsider)).Should().BeEmpty();
        (await JoinableAsync(owner)).Should().BeEmpty("members don't see their own teams");

        var joined = await bob.Client.PostJsonAsync($"/api/joinable-teams/{team}/join", null, HttpStatusCode.OK);
        joined.Str("id").Should().Be(team);
        joined.Str("role").Should().Be("member");
        (await bob.Client.PostJsonAsync("/api/joinable-teams/acme/join", null, HttpStatusCode.OK))
            .Str("id").Should().Be(team, "joining again (by slug) is harmless");
        (await JoinableAsync(bob)).Should().BeEmpty();
        (await factory.WithScopeAsync(sp => sp.GetRequiredService<IAccountsDbContext>().ClaimSyncRequests.CountAsync()))
            .Should().BeGreaterThan(0, "a new membership queues a claim sync");

        (await unverified.Client.PostJsonAsync($"/api/joinable-teams/{team}/join", null, HttpStatusCode.NotFound))
            .Code().Should().Be("workspace-not-found");
        (await outsider.Client.PostJsonAsync($"/api/joinable-teams/{team}/join", null, HttpStatusCode.NotFound))
            .Code().Should().Be("workspace-not-found");

        // No longer allowed: nobody new finds or joins it, and Bob stays.
        await owner.Client.DeleteAsync($"/api/workspaces/{team}/email-domains/ACME.com", HttpStatusCode.NoContent);
        var eve = new TestUser(factory, "Eve", email: "eve@acme.com");
        (await JoinableAsync(eve)).Should().BeEmpty();
        (await eve.Client.PostJsonAsync($"/api/joinable-teams/{team}/join", null, HttpStatusCode.NotFound))
            .Code().Should().Be("workspace-not-found");
        (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/members")).GetArrayLength().Should().Be(2);
        (await owner.Client.DeleteAsync($"/api/workspaces/{team}/email-domains/acme.com", HttpStatusCode.NotFound))
            .Code().Should().Be("email-domain-not-found");

        (await ActionsAsync(owner, team)).Should().ContainInOrder(
            "email_domain.removed acme.com -",
            "member.joined_by_domain acme.com member",
            "email_domain.added acme.com -");
    }

    [Fact]
    public async Task AllowedDomains_Rules()
    {
        await using var factory = new AccountsApiFactory(configureServices: AccountsApiFactory.FreeMemberLimit(10));
        var owner = new TestUser(factory, "Owner", email: "owner@acme.com");
        var admin = new TestUser(factory, "Admin", email: "admin@acme.com");
        var viewer = new TestUser(factory, "Viewer", email: "viewer@acme.com");
        var gmailOwner = new TestUser(factory, "Gus", email: "gus@gmail.com");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, admin, "admin");
        await owner.AddMemberAsync(team, viewer, "viewer");

        (await AddDomainAsync(owner, team, "not a domain", HttpStatusCode.BadRequest)).Code().Should().Be("invalid-domain");
        (await AddDomainAsync(owner, team, "localhost", HttpStatusCode.BadRequest)).Code().Should().Be("invalid-domain");
        (await AddDomainAsync(owner, team, "gmail.com", HttpStatusCode.BadRequest)).Code().Should().Be("public-email-domain");
        (await AddDomainAsync(owner, team, "yahoo.co.uk", HttpStatusCode.BadRequest)).Code().Should().Be("public-email-domain");
        (await AddDomainAsync(owner, team, "other.com", HttpStatusCode.Forbidden)).Code().Should().Be("domain-not-verified");
        (await AddDomainAsync(owner, team, "sub.acme.com", HttpStatusCode.Forbidden)).Code().Should().Be("domain-not-verified");
        (await AddDomainAsync(admin, team, "acme.com", HttpStatusCode.Forbidden)).Code().Should().Be("owner-only");
        await AddDomainAsync(owner, team, "acme.com");
        (await AddDomainAsync(owner, team, "ACME.com", HttpStatusCode.Conflict)).Code().Should().Be("email-domain-exists");

        // Owners and Admins see the list; only Owners change it.
        (await admin.Client.GetJsonAsync($"/api/workspaces/{team}/email-domains")).GetArrayLength().Should().Be(1);
        (await admin.Client.GetJsonAsync($"/api/workspaces/{team}")).GetProperty("permissions")
            .GetProperty("canManageEmailDomains").GetBoolean().Should().BeFalse();
        (await viewer.Client.GetJsonAsync($"/api/workspaces/{team}/email-domains", HttpStatusCode.Forbidden))
            .Code().Should().Be("insufficient-role");
        (await admin.Client.DeleteAsync($"/api/workspaces/{team}/email-domains/acme.com", HttpStatusCode.Forbidden))
            .Code().Should().Be("owner-only");

        // A Personal workspace has no other members; a public provider's Owner can't allow theirs.
        var personal = (await gmailOwner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        (await AddDomainAsync(gmailOwner, personal, "gmail.com", HttpStatusCode.Conflict)).Code().Should().Be("personal-workspace");
        var gusTeam = (await gmailOwner.CreateTeamAsync("Gus", "gus-team")).Str("id");
        (await AddDomainAsync(gmailOwner, gusTeam, "gmail.com", HttpStatusCode.BadRequest)).Code().Should().Be("public-email-domain");
        (await AddDomainAsync(new TestUser(factory, "Stranger", email: "s@acme.com"), team, "acme.com", HttpStatusCode.NotFound))
            .Code().Should().Be("workspace-not-found");
    }

    [Fact]
    public async Task JoiningByDomain_RespectsTheMemberLimit()
    {
        await using var factory = new AccountsApiFactory(configureServices: AccountsApiFactory.FreeMemberLimit(2));
        var owner = new TestUser(factory, "Owner", email: "owner@acme.com");
        var bob = new TestUser(factory, "Bob", email: "bob@acme.com");
        var carol = new TestUser(factory, "Carol", email: "carol@acme.com");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await AddDomainAsync(owner, team, "acme.com");

        await bob.Client.PostJsonAsync($"/api/joinable-teams/{team}/join", null, HttpStatusCode.OK);
        (await carol.Client.PostJsonAsync($"/api/joinable-teams/{team}/join", null, HttpStatusCode.Conflict))
            .Code().Should().Be("member-limit");
    }

    [Fact]
    public async Task InviteLinks_CreatePreviewJoin_UntilUsedUp_ThenRenewAndRevoke()
    {
        await using var factory = new AccountsApiFactory(configureServices: AccountsApiFactory.FreeMemberLimit(10));
        var owner = new TestUser(factory, "Owner");
        var admin = new TestUser(factory, "Admin");
        var bob = new TestUser(factory, "Bob", email: "bob@elsewhere.org");
        var carol = new TestUser(factory, "Carol", emailVerified: false);
        var dave = new TestUser(factory, "Dave");
        var eve = new TestUser(factory, "Eve");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, admin, "admin");

        var created = await CreateLinkAsync(admin, team, new { role = "viewer", expiresInDays = 3, maxUses = 2 });
        var url = created.Str("url");
        url.Should().StartWith($"{AccountsApiFactory.PublicUrl}/join/");
        var link = created.GetProperty("link");
        link.Str("id").Should().StartWith("lnk_");
        link.Str("role").Should().Be("viewer");
        link.Str("status").Should().Be("active");
        link.Str("createdBy").Should().Be("Admin");
        link.GetProperty("maxUses").GetInt32().Should().Be(2);
        link.GetProperty("useCount").GetInt32().Should().Be(0);
        link.GetProperty("expiresAt").GetDateTime().Should().Be(factory.Time.GetUtcNow().UtcDateTime.AddDays(3));

        var preview = await factory.CreateClient().PostJsonAsync("/api/invite-links/preview", new { token = TokenOf(url) }, HttpStatusCode.OK);
        preview.Str("workspaceName").Should().Be("Acme");
        preview.Str("role").Should().Be("viewer");
        preview.Str("createdBy").Should().Be("Admin");
        preview.GetProperty("memberCount").GetInt32().Should().Be(2);
        preview.Str("status").Should().Be("active");
        (await factory.CreateClient().PostJsonAsync("/api/invite-links/preview", new { token = "made-up" }, HttpStatusCode.NotFound))
            .Code().Should().Be("invite-link-not-found");
        await factory.CreateClient().PostJsonAsync("/api/invite-links/join", new { token = TokenOf(url) }, HttpStatusCode.Unauthorized);

        // Any verified email may join, with the link's role; an unverified one may not.
        (await JoinByLinkAsync(carol, url, HttpStatusCode.Forbidden)).Code().Should().Be("email-not-verified");
        var joined = await JoinByLinkAsync(bob, url);
        joined.Str("id").Should().Be(team);
        joined.Str("role").Should().Be("viewer");
        (await JoinByLinkAsync(bob, url)).Str("id").Should().Be(team, "joining again uses nothing");
        await JoinByLinkAsync(dave, url);
        (await JoinByLinkAsync(eve, url, HttpStatusCode.Conflict)).Code().Should().Be("invite-link-used-up");
        var listed = await owner.Client.GetJsonAsync($"/api/workspaces/{team}/invite-links");
        listed[0].Str("status").Should().Be("usedUp");
        listed[0].GetProperty("useCount").GetInt32().Should().Be(2);
        listed[0].GetProperty("lastUsedAt").GetDateTime().Should().Be(factory.Time.GetUtcNow().UtcDateTime);

        // Renewing gives a new address, expiry and use count; the old address stops working.
        factory.Time.Advance(TimeSpan.FromDays(1));
        var renewed = await owner.Client.PostJsonAsync($"/api/workspaces/{team}/invite-links/{link.Str("id")}/renew",
            new { expiresInDays = 30, maxUses = 400 }, HttpStatusCode.OK);
        renewed.Str("url").Should().NotBe(url);
        renewed.GetProperty("link").Str("status").Should().Be("active");
        renewed.GetProperty("link").GetProperty("useCount").GetInt32().Should().Be(0);
        renewed.GetProperty("link").GetProperty("renewedAt").GetDateTime().Should().Be(factory.Time.GetUtcNow().UtcDateTime);
        (await JoinByLinkAsync(eve, url, HttpStatusCode.NotFound)).Code().Should().Be("invite-link-not-found");
        (await JoinByLinkAsync(eve, renewed.Str("url"))).Str("role").Should().Be("viewer");

        await owner.Client.DeleteAsync($"/api/workspaces/{team}/invite-links/{link.Str("id")}", HttpStatusCode.NoContent);
        var frank = new TestUser(factory, "Frank");
        (await JoinByLinkAsync(frank, renewed.Str("url"), HttpStatusCode.Conflict)).Code().Should().Be("invite-link-revoked");
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/invite-links/{link.Str("id")}/renew", null, HttpStatusCode.Conflict))
            .Code().Should().Be("invite-link-revoked");
        (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/invite-links")).GetArrayLength().Should().Be(0);
        (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/invite-links?all=true"))[0].Str("status").Should().Be("revoked");

        (await ActionsAsync(owner, team)).Take(7).Should().Equal(
            "invite_link.revoked - viewer",
            "member.joined_by_link - viewer",
            "invite_link.renewed - viewer",
            "member.joined_by_link - viewer",
            "member.joined_by_link - viewer",
            "invite_link.created - viewer",
            "member.joined - admin");
    }

    [Fact]
    public async Task InviteLinks_Rules()
    {
        await using var factory = new AccountsApiFactory(configureServices: AccountsApiFactory.FreeMemberLimit(2));
        var owner = new TestUser(factory, "Owner");
        var member = new TestUser(factory, "Member");
        var bob = new TestUser(factory, "Bob");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, member, "member");

        (await CreateLinkAsync(owner, team, new { role = "owner" }, HttpStatusCode.BadRequest)).Code().Should().Be("invalid-role");
        (await CreateLinkAsync(owner, team, new { role = "admin" }, HttpStatusCode.BadRequest)).Code().Should().Be("invalid-role");
        (await CreateLinkAsync(owner, team, new { expiresInDays = 31 }, HttpStatusCode.BadRequest)).Code().Should().Be("invalid-expiry");
        (await CreateLinkAsync(owner, team, new { expiresInDays = 0 }, HttpStatusCode.BadRequest)).Code().Should().Be("invalid-expiry");
        (await CreateLinkAsync(owner, team, new { maxUses = 401 }, HttpStatusCode.BadRequest)).Code().Should().Be("invalid-max-uses");
        (await CreateLinkAsync(member, team, null, HttpStatusCode.Forbidden)).Code().Should().Be("insufficient-role");
        (await member.Client.GetJsonAsync($"/api/workspaces/{team}/invite-links", HttpStatusCode.Forbidden))
            .Code().Should().Be("insufficient-role");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        (await CreateLinkAsync(owner, personal, null, HttpStatusCode.Conflict)).Code().Should().Be("personal-workspace");

        // Defaults: a Member link for 7 days and 50 people.
        var created = await CreateLinkAsync(owner, team);
        var link = created.GetProperty("link");
        link.Str("role").Should().Be("member");
        link.GetProperty("maxUses").GetInt32().Should().Be(50);
        link.GetProperty("expiresAt").GetDateTime().Should().Be(factory.Time.GetUtcNow().UtcDateTime.AddDays(7));
        (await member.Client.DeleteAsync($"/api/workspaces/{team}/invite-links/{link.Str("id")}", HttpStatusCode.Forbidden))
            .Code().Should().Be("insufficient-role");

        // The member limit applies; nothing is used up by a refusal.
        (await JoinByLinkAsync(bob, created.Str("url"), HttpStatusCode.Conflict)).Code().Should().Be("member-limit");
        (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/invite-links"))[0].GetProperty("useCount").GetInt32().Should().Be(0);

        // Expired links can't be used; another Team's link ID isn't found.
        factory.Time.Advance(TimeSpan.FromDays(7));
        (await JoinByLinkAsync(bob, created.Str("url"), HttpStatusCode.Conflict)).Code().Should().Be("invite-link-expired");
        var other = (await bob.CreateTeamAsync("Other", "other")).Str("id");
        (await bob.Client.DeleteAsync($"/api/workspaces/{other}/invite-links/{link.Str("id")}", HttpStatusCode.NotFound))
            .Code().Should().Be("invite-link-not-found");
    }

    [Fact]
    public async Task ATeam_HasAtMostTwentyActiveLinks()
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        string Renew(string id) => $"/api/workspaces/{team}/invite-links/{id}/renew";
        var shortLived = (await CreateLinkAsync(owner, team, new { expiresInDays = 1 })).GetProperty("link").Str("id");
        var ids = new List<string>();
        for (var i = 1; i < InviteLink.MaxActivePerWorkspace; i++)
            ids.Add((await CreateLinkAsync(owner, team)).GetProperty("link").Str("id"));
        (await CreateLinkAsync(owner, team, null, HttpStatusCode.Conflict)).Code().Should().Be("invite-link-limit");

        // An expired link doesn't count, until it is renewed; renewing an active one always works.
        factory.Time.Advance(TimeSpan.FromDays(2));
        var latest = (await CreateLinkAsync(owner, team)).GetProperty("link").Str("id");
        (await owner.Client.PostJsonAsync(Renew(shortLived), null, HttpStatusCode.Conflict)).Code().Should().Be("invite-link-limit");
        await owner.Client.PostJsonAsync(Renew(ids[0]), null, HttpStatusCode.OK);
        await owner.Client.DeleteAsync($"/api/workspaces/{team}/invite-links/{latest}", HttpStatusCode.NoContent);
        await owner.Client.PostJsonAsync(Renew(shortLived), null, HttpStatusCode.OK);
    }

    [Fact]
    public async Task DeletingATeam_RevokesItsInvitationsAndLinks_AndDropsItsDomains()
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner", email: "owner@acme.com");
        var bob = new TestUser(factory, "Bob", email: "bob@acme.com");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var invitation = await owner.InviteAsync(team, "carol@example.com");
        var link = await CreateLinkAsync(owner, team);
        await AddDomainAsync(owner, team, "acme.com");

        await owner.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);

        (await JoinableAsync(bob)).Should().BeEmpty();
        (await factory.CreateClient().PostJsonAsync("/api/invite-links/preview", new { token = TokenOf(link.Str("url")) }, HttpStatusCode.NotFound))
            .Code().Should().Be("invite-link-not-found");
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<IAccountsDbContext>();
            var invitationId = invitation.GetProperty("invitation").Str("id");
            (await db.Invitations.SingleAsync(i => i.Id == invitationId)).RevokedAt.Should().NotBeNull();
            (await db.InviteLinks.SingleAsync()).RevokedAt.Should().NotBeNull();
            (await db.AllowedEmailDomains.CountAsync()).Should().Be(0);
        });
    }

    [Fact]
    public async Task EndedInvitationsAndLinks_ArePruned_NinetyDaysAfterTheyEnded()
    {
        await using var factory = new AccountsApiFactory(configureServices: AccountsApiFactory.FreeMemberLimit(10));
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        Task<int> PruneAsync() =>
            factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new PruneEndedInvitationsCommand()));
        Task<List<string>> EmailsAsync() =>
            factory.WithScopeAsync(sp => sp.GetRequiredService<IAccountsDbContext>().Invitations
                .OrderBy(i => i.Email).Select(i => i.Email).ToListAsync());

        await owner.AddMemberAsync(team, bob);                                    // accepted now
        var revoked = (await owner.InviteAsync(team, "revoked@example.com")).GetProperty("invitation").Str("id");
        await owner.Client.DeleteAsync($"/api/workspaces/{team}/invitations/{revoked}", HttpStatusCode.NoContent);
        await owner.InviteAsync(team, "expired@example.com");                    // expires in 7 days
        var revokedLink = (await CreateLinkAsync(owner, team)).GetProperty("link").Str("id");
        await owner.Client.DeleteAsync($"/api/workspaces/{team}/invite-links/{revokedLink}", HttpStatusCode.NoContent);

        factory.Time.Advance(TimeSpan.FromDays(85));
        await owner.InviteAsync(team, "pending@example.com");
        await CreateLinkAsync(owner, team, new { expiresInDays = 30 });
        (await PruneAsync()).Should().Be(0, "nothing ended 90 days ago yet");

        factory.Time.Advance(TimeSpan.FromDays(6));                               // day 91
        (await PruneAsync()).Should().Be(3, "the accepted and revoked invitations and the revoked link");
        (await EmailsAsync()).Should().Equal("expired@example.com", "pending@example.com");

        factory.Time.Advance(TimeSpan.FromDays(7));                               // day 98: 91 days after the expiry
        (await PruneAsync()).Should().Be(1);
        (await EmailsAsync()).Should().Equal("pending@example.com");
        (await factory.WithScopeAsync(sp => sp.GetRequiredService<IAccountsDbContext>().InviteLinks.CountAsync())).Should().Be(1);
        (await PruneAsync()).Should().Be(0);
    }
}
