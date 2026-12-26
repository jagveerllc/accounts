using System.Net;
using System.Text.Json;
using Accounts.Application.Email;
using Accounts.Domain.Invitations;
using Accounts.Infrastructure.Email;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

public class InvitationTests
{
    [Fact]
    public async Task Invite_Preview_Accept()
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob", email: "bob@example.com");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");

        var created = await owner.InviteAsync(team, "Bob@Example.com", "admin");
        created.GetProperty("emailSent").GetBoolean().Should().BeTrue();
        created.GetProperty("invitation").Str("status").Should().Be("pending");
        var acceptUrl = created.Str("acceptUrl");
        acceptUrl.Should().StartWith("http://localhost:8300/invitations/accept?token=");

        var preview = await factory.CreateClient().PostJsonAsync("/api/invitations/preview",
            new { token = TestUser.TokenFrom(acceptUrl) }, HttpStatusCode.OK);
        preview.Str("workspaceName").Should().Be("Acme");
        preview.Str("role").Should().Be("admin");
        preview.Str("emailHint").Should().Be("B***@Example.com");
        preview.Str("invitedBy").Should().Be("Owner");

        var joined = await bob.AcceptAsync(acceptUrl);
        joined.Str("id").Should().Be(team);
        joined.Str("role").Should().Be("admin");
        (await bob.AcceptAsync(acceptUrl)).Str("id").Should().Be(team, "accepting again is harmless");
        (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/invitations")).GetArrayLength().Should().Be(0);
        (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/invitations?all=true"))[0].Str("status").Should().Be("accepted");
    }

    [Fact]
    public async Task Accept_NeedsTheTokenAndAVerifiedMatchingEmail()
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner");
        var unverified = new TestUser(factory, "Bob", email: "bob@example.com", emailVerified: false);
        var eve = new TestUser(factory, "Eve");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var acceptUrl = (await owner.InviteAsync(team, "bob@example.com")).Str("acceptUrl");

        (await unverified.AcceptAsync(acceptUrl, HttpStatusCode.Forbidden)).Code().Should().Be("email-not-verified");
        (await eve.AcceptAsync(acceptUrl, HttpStatusCode.Forbidden)).Code().Should().Be("email-mismatch");
        (await eve.Client.PostJsonAsync("/api/invitations/accept", new { token = "made-up" }, HttpStatusCode.NotFound))
            .Code().Should().Be("invitation-not-found");
        await factory.CreateClient().PostJsonAsync("/api/invitations/accept", new { token = TestUser.TokenFrom(acceptUrl) }, HttpStatusCode.Unauthorized);

        var verifiedBob = new TestUser(factory, "Bob", email: "BOB@example.com");
        await verifiedBob.AcceptAsync(acceptUrl);
        (await eve.AcceptAsync(acceptUrl, HttpStatusCode.Conflict)).Code().Should().Be("invitation-accepted");
    }

    [Fact]
    public async Task ExpiredAndRevokedInvitations_Fail()
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob");
        var carol = new TestUser(factory, "Carol");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");

        var revoked = await owner.InviteAsync(team, bob.Email);
        await owner.Client.DeleteAsync($"/api/workspaces/{team}/invitations/{revoked.GetProperty("invitation").Str("id")}", HttpStatusCode.NoContent);
        (await bob.AcceptAsync(revoked.Str("acceptUrl"), HttpStatusCode.Conflict)).Code().Should().Be("invitation-revoked");

        var expiring = await owner.InviteAsync(team, carol.Email);
        expiring.GetProperty("invitation").GetProperty("expiresAt").GetDateTime()
            .Should().Be(factory.Time.GetUtcNow().UtcDateTime.AddDays(7));
        factory.Time.Advance(TimeSpan.FromDays(7));
        (await carol.AcceptAsync(expiring.Str("acceptUrl"), HttpStatusCode.Conflict)).Code().Should().Be("invitation-expired");

        // An expired invitation no longer blocks a new one.
        await owner.InviteAsync(team, carol.Email);
    }

    [Fact]
    public async Task Resend_GivesANewLinkAndExpiry_AndRenewsAnExpiredInvitation()
    {
        var email = new RecordingEmailSender();
        await using var factory = new AccountsApiFactory(configureServices: services =>
            services.AddSingleton<IEmailSender>(email));
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var first = await owner.InviteAsync(team, bob.Email);
        var id = first.GetProperty("invitation").Str("id");

        factory.Time.Advance(TimeSpan.FromDays(8));
        (await bob.AcceptAsync(first.Str("acceptUrl"), HttpStatusCode.Conflict)).Code().Should().Be("invitation-expired");

        var resent = await owner.Client.PostJsonAsync($"/api/workspaces/{team}/invitations/{id}/resend", null, HttpStatusCode.OK);
        resent.GetProperty("emailSent").GetBoolean().Should().BeTrue();
        resent.GetProperty("invitation").Str("id").Should().Be(id);
        resent.GetProperty("invitation").Str("status").Should().Be("pending");
        resent.GetProperty("invitation").Str("invitedBy").Should().Be("Owner");
        resent.GetProperty("invitation").GetProperty("lastSentAt").GetDateTime().Should().Be(factory.Time.GetUtcNow().UtcDateTime);
        resent.GetProperty("invitation").GetProperty("expiresAt").GetDateTime()
            .Should().Be(factory.Time.GetUtcNow().UtcDateTime.AddDays(7));
        resent.Str("acceptUrl").Should().NotBe(first.Str("acceptUrl"));
        email.Invitations.Should().HaveCount(2);
        email.Invitations[1].AcceptUrl.Should().Be(resent.Str("acceptUrl"));
        (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/invitations")).GetArrayLength().Should().Be(1);

        // The old link is dead; the new one works.
        (await bob.AcceptAsync(first.Str("acceptUrl"), HttpStatusCode.NotFound)).Code().Should().Be("invitation-not-found");
        await bob.AcceptAsync(resent.Str("acceptUrl"));
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/invitations/{id}/resend", null, HttpStatusCode.Conflict))
            .Code().Should().Be("invitation-accepted");
    }

    [Fact]
    public async Task Resend_Rules()
    {
        await using var factory = new AccountsApiFactory(configureServices: AccountsApiFactory.FreeMemberLimit(3));
        var owner = new TestUser(factory, "Owner");
        var admin = new TestUser(factory, "Admin");
        var viewer = new TestUser(factory, "Viewer");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, admin, "admin");
        var ownerInvite = (await owner.InviteAsync(team, "boss@example.com", "owner")).GetProperty("invitation").Str("id");
        var revoked = (await owner.InviteAsync(team, "gone@example.com")).GetProperty("invitation").Str("id");
        await owner.Client.DeleteAsync($"/api/workspaces/{team}/invitations/{revoked}", HttpStatusCode.NoContent);

        string Resend(string id) => $"/api/workspaces/{team}/invitations/{id}/resend";
        (await admin.Client.DeleteAsync($"/api/workspaces/{team}/invitations/{ownerInvite.ToUpperInvariant()}", HttpStatusCode.Forbidden))
            .Code().Should().Be("owner-only");
        (await admin.Client.PostJsonAsync(Resend(ownerInvite), null, HttpStatusCode.Forbidden)).Code().Should().Be("owner-only");
        (await owner.Client.PostJsonAsync(Resend(revoked), null, HttpStatusCode.Conflict)).Code().Should().Be("invitation-revoked");
        (await owner.Client.PostJsonAsync(Resend("inv_01jxxxxxxxxxxxxxxxxxxxxxxx"), null, HttpStatusCode.NotFound))
            .Code().Should().Be("invitation-not-found");

        // An expired invitation isn't renewed while a newer one to the same address is pending.
        var old = (await owner.InviteAsync(team, "carol@example.com")).GetProperty("invitation").Str("id");
        factory.Time.Advance(TimeSpan.FromDays(8));
        await owner.InviteAsync(team, "carol@example.com");
        (await owner.Client.PostJsonAsync(Resend(old), null, HttpStatusCode.Conflict)).Code().Should().Be("invitation-exists");

        // Full: three members of three (Free), so no invitation is sent again either.
        await owner.AddMemberAsync(team, viewer, "viewer");
        var pending = (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/invitations"))[0].Str("id");
        (await owner.Client.PostJsonAsync(Resend(pending), null, HttpStatusCode.Conflict)).Code().Should().Be("member-limit");

        // Non-managers learn nothing.
        (await viewer.Client.PostJsonAsync(Resend(pending), null, HttpStatusCode.Forbidden)).Code().Should().Be("insufficient-role");
    }

    [Fact]
    public async Task Invite_Rules()
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner");
        var admin = new TestUser(factory, "Admin");
        var member = new TestUser(factory, "Member");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, admin, "admin");

        (await owner.InviteAsync(team, admin.Email.ToUpperInvariant(), expected: HttpStatusCode.Conflict)).Code().Should().Be("already-member");
        await owner.InviteAsync(team, member.Email);
        (await owner.InviteAsync(team, member.Email, expected: HttpStatusCode.Conflict)).Code().Should().Be("invitation-exists");
        (await admin.InviteAsync(team, "x@example.com", "owner", HttpStatusCode.Forbidden)).Code().Should().Be("owner-only");
        (await owner.InviteAsync(team, "not-an-email", expected: HttpStatusCode.BadRequest)).Code().Should().Be("validation");

        await member.AcceptAsync((await owner.Client.PostJsonAsync($"/api/workspaces/{team}/invitations",
            new { email = "member2@example.com", role = "member" }, HttpStatusCode.Created)).Str("acceptUrl"), HttpStatusCode.Forbidden);
        var memberTeam = (await member.CreateTeamAsync("Member's")).Str("id");
        (await member.Client.GetJsonAsync($"/api/workspaces/{team}/invitations", HttpStatusCode.NotFound)).Code().Should().Be("workspace-not-found");
        memberTeam.Should().NotBe(team);
    }

    [Fact]
    public async Task MembersAndViewers_CannotSeeOrManageInvitations()
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner");
        var viewer = new TestUser(factory, "Viewer");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, viewer, "viewer");
        var pending = await owner.InviteAsync(team, "x@example.com");

        (await viewer.Client.GetJsonAsync($"/api/workspaces/{team}/invitations", HttpStatusCode.Forbidden)).Code().Should().Be("insufficient-role");
        (await viewer.InviteAsync(team, "y@example.com", expected: HttpStatusCode.Forbidden)).Code().Should().Be("insufficient-role");
        await viewer.Client.DeleteAsync($"/api/workspaces/{team}/invitations/{pending.GetProperty("invitation").Str("id")}", HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task PendingInvitationsDontCount_ButAcceptingFailsCleanlyWhenFull()
    {
        await using var factory = new AccountsApiFactory(configureServices: AccountsApiFactory.FreeMemberLimit(3));
        var owner = new TestUser(factory, "Owner");
        var users = new[] { new TestUser(factory, "Bob"), new TestUser(factory, "Carol"), new TestUser(factory, "Dan") };
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");

        var links = new List<string>();
        foreach (var user in users)
            links.Add((await owner.InviteAsync(team, user.Email)).Str("acceptUrl"));

        await users[0].AcceptAsync(links[0]);
        await users[1].AcceptAsync(links[1]);
        var full = await users[2].AcceptAsync(links[2], HttpStatusCode.Conflict);
        full.Code().Should().Be("member-limit");
        full.Str("detail").Should().Contain("full");

        (await owner.InviteAsync(team, "late@example.com", expected: HttpStatusCode.Conflict)).Code().Should().Be("member-limit");
        (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/members")).GetArrayLength().Should().Be(3);

        // Removing a member frees a place; the pending invitation still works.
        await owner.Client.DeleteAsync($"/api/workspaces/{team}/members/{await users[0].AccountIdAsync()}", HttpStatusCode.NoContent);
        await users[2].AcceptAsync(links[2]);
    }

    [Fact]
    public async Task Invitations_UseTheConfiguredEmailSender()
    {
        var email = new RecordingEmailSender();
        await using var factory = new AccountsApiFactory(configureServices: services =>
            services.AddSingleton<IEmailSender>(email));
        var owner = new TestUser(factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");

        var created = await owner.InviteAsync(team, "bob@example.com", "viewer");

        email.Invitations.Should().ContainSingle();
        email.Invitations[0].To.Should().Be("bob@example.com");
        email.Invitations[0].WorkspaceName.Should().Be("Acme");
        email.Invitations[0].AcceptUrl.Should().Be(created.Str("acceptUrl"));
        InvitationMessage.Body(email.Invitations[0]).Should().StartWith("Owner (owner@example.com) invited you to join the team \"Acme\" as a Viewer.");
    }

    [Fact]
    public async Task ASenderNeedsAVerifiedAddress_AndHasOneDailyLimitForTeamsAndApps()
    {
        await using var factory = new AccountsApiFactory(
            new Dictionary<string, string?> { ["App:ProductLinks:arxtic:AppUrl"] = "https://app.arxtic.test" });
        var unverified = new TestUser(factory, "Eve", emailVerified: false);
        var evil = (await unverified.CreateTeamAsync("Evil", "evil")).Str("id");
        (await unverified.InviteAsync(evil, "x@example.com", expected: HttpStatusCode.Forbidden)).Code().Should().Be("email-not-verified");

        var owner = new TestUser(factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var app = factory.ClientFor(TestTokens.Service("arxtic-service"));
        Task<JsonElement> ShareAsync(string address, HttpStatusCode expected) => app.PostJsonAsync("/v1/emails/invitations", new
        {
            product = "arxtic", fromSub = owner.Sub, address, title = "Plan", url = "https://app.arxtic.test/d/1", idempotencyKey = address
        }, expected);
        await ShareAsync("guest0@example.com", HttpStatusCode.Accepted);
        for (var i = 1; i < InvitedAddress.SenderDailyLimit - 1; i++)
            await owner.InviteAsync(team, $"guest{i}@example.com");
        // Sending one again writes to somebody too.
        var pending = (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/invitations"))[0].Str("id");
        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/invitations/{pending}/resend", null, HttpStatusCode.OK);

        (await owner.InviteAsync(team, "late@example.com", expected: HttpStatusCode.TooManyRequests)).Code().Should().Be("too-many-invitations");
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/invitations/{pending}/resend", null, HttpStatusCode.TooManyRequests))
            .Code().Should().Be("too-many-invitations");
        (await ShareAsync("late@example.com", HttpStatusCode.TooManyRequests)).Code().Should().Be("too-many-invitations");
        factory.Time.Advance(TimeSpan.FromDays(1));
        await owner.InviteAsync(team, "late@example.com");
    }

    [Fact]
    public async Task FailedEmail_StillCreatesTheInvitation()
    {
        await using var factory = new AccountsApiFactory(configureServices: services =>
            services.AddSingleton<IEmailSender>(new RecordingEmailSender { Failing = { "bob@example.com" } }));
        var owner = new TestUser(factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");

        var created = await owner.InviteAsync(team, "bob@example.com");

        created.GetProperty("emailSent").GetBoolean().Should().BeFalse();
    }
}
