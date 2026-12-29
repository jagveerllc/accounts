using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Accounts.Application.Entitlements;
using Accounts.Domain.Entitlements;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

/// <summary>
/// Download your data (<c>GET /api/account/export</c>, saas-design.md 12.17): the person's profile, preferences,
/// memberships, invitations, agents, own usage and activity as JSON, and nothing of anyone else's.
/// </summary>
public sealed class AccountDataExportTests
{
    private static object Usage(string workspace, string sub, decimal seconds, string key) => new
    {
        workspaceId = workspace, product = "chaox", accountSub = sub, meter = "cloud_cpu_seconds", quantity = seconds,
        idempotencyKey = key
    };

    private static IEnumerable<string> Strings(JsonElement list, string property) =>
        list.EnumerateArray().Select(e => e.GetProperty(property).GetString()!);

    [Fact]
    public async Task Export_HasThePersonsData_AndOnlyTheirs()
    {
        await using var factory = new AccountsApiFactory(configureServices: services =>
        {
            AccountsApiFactory.FreeMemberLimit(10)(services);
            AccountsApiFactory.Catalog(c => (c.Products["caxadia"].Tiers["free"].Features ??= []).Add("agent_members"))(services);
        });
        var ada = new TestUser(factory, "Ada", email: "ada@example.com");
        var bob = new TestUser(factory, "Bob");
        var carol = new TestUser(factory, "Carol");
        var acme = (await ada.CreateTeamAsync("Acme", "acme")).Str("id");
        await ada.AddMemberAsync(acme, bob);
        await ada.InviteAsync(acme, "dan@example.com", "viewer");
        var carols = (await carol.CreateTeamAsync("Carols", "carols")).Str("id");
        await carol.AddMemberAsync(carols, ada, "admin");
        await carol.InviteAsync(carols, "eve@example.com");
        var link = (await ada.Client.PostJsonAsync($"/api/workspaces/{acme}/invite-links", new { role = "viewer" }, HttpStatusCode.Created))
            .Str("url");
        await ada.Client.PostJsonAsync($"/api/workspaces/{acme}/email-domains", new { domain = "example.com" }, HttpStatusCode.Created);
        await carol.Client.PostJsonAsync($"/api/workspaces/{carols}/invite-links", new { }, HttpStatusCode.Created);
        await ada.Client.PutJsonAsync("/api/account/notifications",
            new { activity = true, digest = "weekly", usageAlerts = new { includedUsage = new[] { 50, 100 }, spendLimit = Array.Empty<int>() } }, HttpStatusCode.OK);
        var caxadia = factory.ClientFor(TestTokens.Service("caxadia-service"));
        await caxadia.PostJsonAsync($"/v1/workspaces/{acme}/agents",
            new { product = "caxadia", actorSub = ada.Sub, agentRef = "scout", name = "Scout", role = "viewer" }, HttpStatusCode.Created);
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));
        var personal = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");
        await chaox.UseAsync(Usage(personal, ada.Sub, 100, "a1"));
        await chaox.UseAsync(Usage(personal, ada.Sub, 50, "a2"));
        await carol.Client.PostJsonAsync($"/api/workspaces/{carols}/dev/credit", new { amountUsd = 1 }, HttpStatusCode.OK);
        await chaox.UseAsync(Usage(carols, carol.Sub, 70, "c1"));

        var response = await ada.Client.GetAsync("/api/account/export");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        response.Content.Headers.ContentDisposition!.FileNameStar.Should().Be("account-data-2026-10-15.json");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var export = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        export.Str("format").Should().Be("account-export/1");
        export.GetProperty("account").Str("email").Should().Be("ada@example.com");
        export.GetProperty("account").Str("sub").Should().Be(ada.Sub);
        export.GetProperty("notificationPreferences").GetProperty("usageAlerts").GetProperty("includedUsage")
            .EnumerateArray().Select(t => t.GetInt32()).Should().Equal(50, 100);
        var memberships = export.GetProperty("memberships");
        memberships.EnumerateArray().Select(m => (m.Str("name"), m.Str("role"))).Should().Equal(
            ("Personal", "owner"), ("Acme", "owner"), ("Carols", "admin"));
        export.GetProperty("invitationsSent").EnumerateArray().Select(i => (i.Str("email"), i.Str("status"), i.Str("workspaceName")))
            .Should().BeEquivalentTo([("bob@example.com", "accepted", "Acme"), ("dan@example.com", "pending", "Acme")]);
        var received = export.GetProperty("invitationsReceived").EnumerateArray().Should().ContainSingle().Subject;
        (received.Str("workspaceName"), received.Str("invitedByName"), received.Str("role"), received.Str("status"))
            .Should().Be(("Carols", "Carol", "admin", "accepted"));
        var created = export.GetProperty("inviteLinksCreated").EnumerateArray().Should().ContainSingle("Carol's link isn't Ada's").Subject;
        (created.Str("workspaceName"), created.Str("role"), created.Str("status"), created.GetProperty("useCount").GetInt32())
            .Should().Be(("Acme", "viewer", "active", 0));
        var domain = export.GetProperty("emailDomainsAdded").EnumerateArray().Should().ContainSingle().Subject;
        (domain.Str("domain"), domain.Str("workspaceName")).Should().Be(("example.com", "Acme"));
        var agent = export.GetProperty("agentsCreated").EnumerateArray().Should().ContainSingle().Subject;
        (agent.Str("name"), agent.Str("product"), agent.Str("workspaceName")).Should().Be(("Scout", "caxadia", "Acme"));
        export.GetProperty("usageRecords").EnumerateArray().Select(r => (r.Str("quantity"), r.Str("amountUsd"), r.Str("workspaceId")))
            .Should().BeEquivalentTo([("100", "0.005000", personal), ("50", "0.002500", personal)], "Carol's usage isn't Ada's");
        var actions = Strings(export.GetProperty("activity"), "action").ToList();
        actions.Should().Contain(["workspace.created", "invitation.sent", "member.joined", "agent.added"]);
        actions.Count(a => a == "member.joined").Should().Be(1, "Bob joining Acme is about Bob, not Ada");

        var text = export.GetRawText();
        text.Should().NotContain("eve@example.com", "Carol's other invitations aren't Ada's");
        text.Should().NotContain(carol.Sub).And.NotContain(bob.Sub);
        text.Should().NotContain(Uri.UnescapeDataString(new Uri(link).AbsolutePath["/join/".Length..]), "a link's token is never exported");
    }

    [Fact]
    public async Task InvitesBelongToTheirAcceptorOrTheVerifiedRecipient()
    {
        await using var factory = new AccountsApiFactory(configureServices: AccountsApiFactory.FreeMemberLimit(10));
        var owner = new TestUser(factory, "Ada");
        var recipient = new TestUser(factory, "Bob");
        var unverified = new TestUser(factory, "Unverified", recipient.Email, emailVerified: false);
        var laterOwner = new TestUser(factory, "Later", recipient.Email);
        var first = (await owner.CreateTeamAsync("First", "first")).Str("id");
        var second = (await owner.CreateTeamAsync("Second", "second")).Str("id");
        await owner.AddMemberAsync(first, recipient);
        await owner.InviteAsync(second, recipient.Email);

        static async Task<IEnumerable<string>> Received(TestUser user) =>
            Strings((await user.Client.GetJsonAsync("/api/account/export")).GetProperty("invitationsReceived"), "workspaceName");

        (await Received(unverified)).Should().BeEmpty();
        (await Received(laterOwner)).Should().Equal("Second");
        (await Received(recipient)).Should().BeEquivalentTo(["First", "Second"]);
    }

    [Fact]
    public async Task Export_HasRequestsForAccessAndTheirAnswers_WithoutAnOperatorsWords()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada");
        var bob = new TestUser(factory, "Bob");
        var workspace = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var (adaId, bobId) = (await ada.AccountIdAsync(), await bob.AccountIdAsync());
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            OperatorDecision Decision(string scope, string target, string action, string actor, string reason, int minute) => new()
            {
                Id = Guid.NewGuid(), Scope = scope, Target = target, Action = action, Actor = actor, Reason = reason,
                Revision = minute, CreatedAt = new DateTime(2026, 10, 1, 9, minute, 0, DateTimeKind.Utc)
            };
            db.OperatorDecisions.AddRange(
                Decision("admission", ada.Sub, "allow", "sub-operator", "Known customer", 1),
                Decision(InstanceMembership.Scope("ayrport", adaId), workspace, "pending", adaId, "Requested instance admission", 2),
                Decision(InstanceMembership.Scope("chaox", bobId), workspace, "deny", "sub-operator", "Not Ada's", 3),
                Decision("product:ayrport", workspace, "allow", "sub-operator", "A workspace's, not a person's", 4));
            await db.SaveChangesAsync();
            return true;
        });

        var requests = (await ada.Client.GetJsonAsync("/api/account/export")).GetProperty("accessRequests");
        requests.EnumerateArray().Select(r => (r.GetProperty("app").GetString(), r.GetProperty("workspaceId").GetString(),
                r.Str("status"), r.GetProperty("reason").GetString()))
            .Should().Equal((null, null, "allow", null), ("ayrport", workspace, "pending", "Requested instance admission"));
    }

    /// <summary>
    /// Tables with an account, a subject or an email address, and why the export has or hasn't got them. A new one fails
    /// this test until it is exported (saas-design.md 12.17) or listed here with a reason.
    /// </summary>
    [Fact]
    public void Every_table_about_a_person_is_exported_or_left_out_for_a_reason()
    {
        string[] exported =
        [
            "Account", "NotificationPreferences", "AccountSetting", "WorkspaceMember", "ConnectorGrant", "Invitation", "InviteLink",
            "AllowedEmailDomain", "WorkspaceAgent", "UsageRecord", "WorkspaceActivity", "OperatorDecision",
            "StaffDecision", // Own invitation requests and outcomes. Internal audit details identify staff and other parties.
            "Report", "ReportDecision", "ReportAppeal", "TakenHandle", "ProfilePicture", "ProfileRelation", "ProfileReader"
        ];
        var left = new Dictionary<string, string>
        {
            ["AccountDeletion"] = "exists only after the account is gone",
            ["NotificationEmail"] = "an email on its way; what it tells is in the activity",
            ["BillingCustomerUpdate"] = "a queued update of the workspace's Stripe customer",
            ["WorkspaceBilling"] = "the workspace's billing",
            ["ClaimSyncRequest"] = "a queued update of the sign-in claim",
            ["IdentityProvisioningRetry"] = "exists only until the account does",
            ["CreditGrant"] = "the workspace's billing",
            ["UsageDailyRollup"] = "sums of the exported usage records",
            ["CatalogJournalEntry"] = "commercial approval history for the installation, including other operators' identities",
            ["ProfileRestriction"] = "internal moderation feed positions; the profile export includes the resulting visibility",
            ["ProfileClearance"] = "internal moderation record, including a third party's identity; owners receive the reason directly",
            ["ProfileChange"] = "a pointer to what changed, for the apps; the profile itself is exported",
            ["UsageReservation"] = "usage in progress; what is used becomes a usage record"
        };
        using var factory = new AccountsApiFactory();
        using var scope = factory.Services.CreateScope();
        var personal = new Regex("Account(Id)?$|ProfileId$|Sub$|Actor|Email|Target|(ed|Created|Requested)By$|Username");
        var tables = scope.ServiceProvider.GetRequiredService<AccountsDbContext>().Model.GetEntityTypes()
            .Where(t => t.GetProperties().Any(p => personal.IsMatch(p.Name)))
            .Select(t => t.ClrType.Name).ToList();
        tables.Should().BeEquivalentTo(exported.Concat(left.Keys));
    }

    [Fact]
    public async Task Export_IsRateLimited_AndNeedsSigningIn()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada");
        for (var i = 0; i < 5; i++)
            (await ada.Client.GetAsync("/api/account/export")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ada.Client.GetAsync("/api/account/export")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await factory.CreateClient().GetAsync("/api/account/export")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
