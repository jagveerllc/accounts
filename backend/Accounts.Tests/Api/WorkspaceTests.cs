using System.Net;
using System.Text.Json;
using Accounts.Application.ClaimSync;
using Accounts.Application.Workspaces;
using Accounts.Tests.TestSupport;
using FluentAssertions;

namespace Accounts.Tests.Api;

public class WorkspaceTests
{
    [Fact]
    public async Task Provisioning_HappensOnce_AndPersonalSlugsAreUnique()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada", username: "ada");
        var otherAda = new TestUser(factory, "Ada2", email: "ada@other.example", username: "ada");

        var first = await ada.MeAsync();
        var again = await ada.MeAsync();
        var other = await otherAda.MeAsync();

        again.Str("id").Should().Be(first.Str("id"));
        again.GetProperty("workspaces").GetArrayLength().Should().Be(1);
        var personalSlug = other.GetProperty("workspaces")[0].Str("slug");
        personalSlug.Should().MatchRegex("^personal-[a-z0-9]{6}$", "nothing public comes from sign-in");
        other.GetProperty("handle").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task VeryLongProfiles_AreTruncated_NotRefused()
    {
        await using var factory = new AccountsApiFactory();
        var name = new string('n', 400);
        var user = new TestUser(factory, name, email: new string('e', 300) + "@example.com", username: new string('u', 300));

        var me = await user.MeAsync();

        me.Str("name").Should().HaveLength(255);
        me.Str("email").Should().HaveLength(254);
        me.GetProperty("workspaces")[0].Str("slug").Length.Should().BeInRange(3, 40);
    }

    [Fact]
    public async Task APersonCreatesTenTeamsAMonth_DeletedOnesIncluded()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada");
        for (var i = 0; i < WorkspaceAllowance.MaxNewTeams; i++)
        {
            var team = (await ada.CreateTeamAsync($"Team {i}")).Str("id");
            if (i >= 2)
                await ada.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);
        }

        (await ada.Client.PostJsonAsync("/api/workspaces", new { name = "One more", slug = "acme" }, HttpStatusCode.TooManyRequests))
            .Code().Should().Be("too-many-teams");
        (await ada.Client.GetJsonAsync("/api/handles/acme")).GetProperty("available").GetBoolean().Should().BeTrue();
        await new TestUser(factory, "Bob").CreateTeamAsync("Acme", "acme");
        factory.Time.Advance(WorkspaceAllowance.TeamsPeriod);
        await ada.CreateTeamAsync("One more");
    }

    [Fact]
    public async Task DeletingATeamAndChoosingItsOwners_NeedARecentSignIn()
    {
        await using var factory = new AccountsApiFactory();
        var (ada, bob) = (new TestUser(factory, "Ada"), new TestUser(factory, "Bob"));
        var team = $"/api/workspaces/{(await ada.CreateTeamAsync("Acme")).Str("id")}";
        await ada.AddMemberAsync(team.Split('/')[^1], bob, "admin");
        var accountId = await bob.AccountIdAsync();
        using var stale = ada.SignedInAt(factory.Time.GetUtcNow().AddMinutes(-16));
        using var unknown = ada.SignedInAt(null);

        foreach (var client in new[] { stale, unknown })
        {
            foreach (var answer in new[]
                     {
                         await client.DeleteAsync(team, HttpStatusCode.Forbidden),
                         await client.PostJsonAsync($"{team}/transfer-ownership", new { accountId }, HttpStatusCode.Forbidden),
                         await client.PatchJsonAsync($"{team}/members/{accountId}", new { role = "owner" }, HttpStatusCode.Forbidden),
                         await client.PostJsonAsync($"{team}/invitations", new { email = "eve@example.com", role = "owner" }, HttpStatusCode.Forbidden),
                     })
                answer.Code().Should().Be("sign-in-needed");
        }

        // Every other role is given without one.
        await stale.PatchJsonAsync($"{team}/members/{accountId}", new { role = "member" }, HttpStatusCode.OK);
        await stale.PostJsonAsync($"{team}/invitations", new { email = "eve@example.com", role = "admin" }, HttpStatusCode.Created);

        using var recent = ada.SignedInAt(factory.Time.GetUtcNow().AddMinutes(-14));
        await recent.PatchJsonAsync($"{team}/members/{accountId}", new { role = "owner" }, HttpStatusCode.OK);
        await recent.DeleteAsync(team, HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task APersonOwnsThreeFreeTeams_PaidAndJoinedOnesAside()
    {
        await using var s = BillingSetup.Create();
        var (ada, bob) = (new TestUser(s.Factory, "Ada"), new TestUser(s.Factory, "Bob"));
        var teams = new List<string>();
        foreach (var name in new[] { "One", "Two", "Three" })
            teams.Add((await ada.CreateTeamAsync(name)).Str("id"));
        async Task RefusedAsync(string name = "Four") =>
            (await ada.Client.PostJsonAsync("/api/workspaces", new { name, slug = name.ToLowerInvariant() }, HttpStatusCode.Conflict))
                .Code().Should().Be("too-many-free-teams");
        await RefusedAsync();

        // Being a member of somebody else's Team, or its Admin, is no Team of one's own. Being its Owner is.
        var others = (await bob.CreateTeamAsync("Others")).Str("id");
        await bob.AddMemberAsync(others, ada, "admin");
        var member = $"/api/workspaces/{others}/members/{await ada.AccountIdAsync()}";
        (await bob.Client.PatchJsonAsync(member, new { role = "owner" }, HttpStatusCode.Conflict)).Code().Should().Be("too-many-free-teams");

        // A paid Team doesn't count, and a deleted one is gone.
        await s.SubscribeAsync(ada, teams[0], "chaox", "team", seats: 1);
        await bob.Client.PatchJsonAsync(member, new { role = "owner" }, HttpStatusCode.OK);
        await RefusedAsync();
        await ada.Client.DeleteAsync($"/api/workspaces/{teams[1]}", HttpStatusCode.NoContent);
        await ada.CreateTeamAsync("Four");
        await RefusedAsync("Five");
    }

    [Fact]
    public async Task NobodyGetsMoreWorkspacesThanTheAppsLearnOf()
    {
        await using var factory = new AccountsApiFactory();
        var (ada, bob) = (new TestUser(factory, "Ada"), new TestUser(factory, "Bob"));
        var others = await bob.CreateTeamAsync("Others");
        await ada.HasOldTeamsAsync(WorkspacesClaimBuilder.MaxWorkspaces - 1);
        var invitation = (await bob.InviteAsync(others.Str("id"), ada.Email)).Str("acceptUrl");

        (await ada.Client.PostJsonAsync("/api/workspaces", new { name = "One more" }, HttpStatusCode.Conflict)).Code().Should().Be("too-many-workspaces");
        (await ada.AcceptAsync(invitation, HttpStatusCode.Conflict)).Code().Should().Be("too-many-workspaces");
        await ada.Client.DeleteAsync("/api/workspaces/old-7", HttpStatusCode.NoContent);
        (await ada.AcceptAsync(invitation)).Str("name").Should().Be("Others", "the invitation still works");
    }

    [Fact]
    public async Task Teams_CanBeCreatedRenamedAndDeleted()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada");

        var team = await ada.CreateTeamAsync("Acme", slug: "acme");
        team.Str("kind").Should().Be("team");
        team.GetProperty("permissions").GetProperty("canDelete").GetBoolean().Should().BeTrue();
        (await ada.Client.PostJsonAsync("/api/workspaces", new { name = "Other", slug = "acme" }, HttpStatusCode.Conflict))
            .Code().Should().Be("handle-taken");
        (await ada.Client.PostJsonAsync("/api/workspaces", new { name = "API", slug = "api" }, HttpStatusCode.BadRequest))
            .Code().Should().Be("handle-reserved");
        (await ada.Client.PostJsonAsync("/api/workspaces", new { name = "A", slug = "Not one" }, HttpStatusCode.BadRequest))
            .Code().Should().Be("invalid-handle");
        (await ada.CreateTeamAsync("Acme")).Str("slug").Should().MatchRegex("^acme-[a-z0-9]{6}$");

        var renamed = await ada.Client.PatchJsonAsync("/api/workspaces/acme", new { name = "Acme Inc" }, HttpStatusCode.OK);
        await ada.ChangeHandleAsync(team.Str("id"), "acme-inc");
        renamed.Str("name").Should().Be("Acme Inc");
        await ada.Client.GetJsonAsync("/api/workspaces/acme", HttpStatusCode.NotFound);

        await ada.Client.DeleteAsync("/api/workspaces/acme-inc", HttpStatusCode.NoContent);
        await ada.Client.GetJsonAsync($"/api/workspaces/{team.Str("id")}", HttpStatusCode.NotFound);
        (await ada.Client.GetJsonAsync("/api/workspaces")).EnumerateArray().Select(w => w.Str("slug"))
            .Should().NotContain("acme-inc");
    }

    [Fact]
    public async Task PersonalWorkspace_CannotBeDeletedLeftOrInvitedTo()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada");
        var personal = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");

        (await ada.Client.DeleteAsync($"/api/workspaces/{personal}", HttpStatusCode.Conflict)).Code().Should().Be("personal-workspace");
        (await ada.Client.PostJsonAsync($"/api/workspaces/{personal}/leave", null, HttpStatusCode.Conflict)).Code().Should().Be("personal-workspace");
        (await ada.InviteAsync(personal, "bob@example.com", expected: HttpStatusCode.Conflict)).Code().Should().Be("personal-workspace");
    }

    [Fact]
    public async Task RolesFollowThePlan()
    {
        await using var factory = new AccountsApiFactory(configureServices: AccountsApiFactory.FreeMemberLimit(10));
        var owner = new TestUser(factory, "Owner");
        var admin = new TestUser(factory, "Admin");
        var member = new TestUser(factory, "Member");
        var viewer = new TestUser(factory, "Viewer");
        var outsider = new TestUser(factory, "Outsider");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, admin, "admin");
        await owner.AddMemberAsync(team, member, "member");
        var ownerId = await owner.AccountIdAsync();
        var memberId = await member.AccountIdAsync();

        // Anyone in the workspace can see it and its members; outsiders get 404.
        (await viewer.Client.GetJsonAsync($"/api/workspaces/{team}/members", HttpStatusCode.NotFound)).Code().Should().Be("workspace-not-found");
        await owner.AddMemberAsync(team, viewer, "viewer");
        (await viewer.Client.GetJsonAsync($"/api/workspaces/{team}/members")).GetArrayLength().Should().Be(4);
        await outsider.Client.GetJsonAsync($"/api/workspaces/{team}", HttpStatusCode.NotFound);

        // Rename: Owners and Admins.
        await admin.Client.PatchJsonAsync($"/api/workspaces/{team}", new { name = "Acme 2" }, HttpStatusCode.OK);
        (await member.Client.PatchJsonAsync($"/api/workspaces/{team}", new { name = "Nope" }, HttpStatusCode.Forbidden)).Code().Should().Be("insufficient-role");

        // Roles: Admins manage roles below Owner, never Owners.
        await admin.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{memberId}", new { role = "viewer" }, HttpStatusCode.OK);
        (await admin.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{ownerId}", new { role = "member" }, HttpStatusCode.Forbidden)).Code().Should().Be("owner-only");
        (await admin.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{memberId}", new { role = "owner" }, HttpStatusCode.Forbidden)).Code().Should().Be("owner-only");
        (await member.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{memberId}", new { role = "admin" }, HttpStatusCode.Forbidden)).Code().Should().Be("insufficient-role");
        (await owner.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{ownerId}", new { role = "admin" }, HttpStatusCode.Conflict)).Code().Should().Be("last-owner");

        // Deleting and transferring are Owner-only.
        (await admin.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.Forbidden)).Code().Should().Be("owner-only");
        (await admin.Client.PostJsonAsync($"/api/workspaces/{team}/transfer-ownership", new { accountId = memberId }, HttpStatusCode.Forbidden)).Code().Should().Be("owner-only");

        // Remove: Admins remove members; members can't remove anyone.
        (await viewer.Client.DeleteAsync($"/api/workspaces/{team}/members/{memberId}", HttpStatusCode.Forbidden)).Code().Should().Be("insufficient-role");
        await admin.Client.DeleteAsync($"/api/workspaces/{team}/members/{memberId}", HttpStatusCode.NoContent);
        await member.Client.GetJsonAsync($"/api/workspaces/{team}", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task TransferOwnership_ThenLeave()
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, bob);

        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/leave", null, HttpStatusCode.Conflict)).Code().Should().Be("last-owner");

        var after = await owner.Client.PostJsonAsync($"/api/workspaces/{team}/transfer-ownership",
            new { accountId = await bob.AccountIdAsync() }, HttpStatusCode.OK);
        after.Str("role").Should().Be("admin");
        (await bob.Client.GetJsonAsync($"/api/workspaces/{team}")).Str("role").Should().Be("owner");

        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/leave", null, HttpStatusCode.NoContent);
        await owner.Client.GetJsonAsync($"/api/workspaces/{team}", HttpStatusCode.NotFound);
        (await bob.Client.GetJsonAsync($"/api/workspaces/{team}/members")).GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Entitlements_AreFreeForEveryProduct()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada");
        var team = (await ada.CreateTeamAsync("Acme", "acme")).Str("id");

        var entitlements = await ada.Client.GetJsonAsync($"/api/workspaces/{team}/entitlements");

        entitlements.Str("usageTier").Should().Be("free");
        entitlements.GetProperty("products").EnumerateArray().Should().OnlyContain(p =>
            p.GetProperty("included").GetBoolean() && p.Str("tier") == "free");
        entitlements.GetProperty("members").GetProperty("limit").GetInt32().Should().Be(5);
        entitlements.GetProperty("seats").GetProperty("limit").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        entitlements.Str("includedUsageUsd").Should().Be("0.000000", "Free teams include no usage");
        entitlements.GetProperty("products")[0].GetProperty("limits").GetProperty("projects").GetInt32().Should().Be(25);
    }
}
