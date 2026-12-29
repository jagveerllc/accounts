using System.Net;
using System.Net.Http.Json;
using Accounts.Application.Administration;
using Accounts.Application.Catalog;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

public sealed class AccessProviderTests
{
    private static Dictionary<string, string?> Settings(params AdministrationGrant[] grants)
    {
        var settings = ProviderRequests.Settings(grants);
        settings["Administration:ManageAccess"] = "true";
        return settings;
    }

    private static AdminChange Change(AdminItem item, Dictionary<string, string>? values = null) =>
        new(item.Id, item.Revision, "Access requested at launch", Guid.NewGuid(), values);

    [Fact]
    public async Task Admissions_are_reviewed_privately_and_replay_exactly_without_operator_bypass()
    {
        var settings = Settings(new AdministrationGrant { Subject = "sub-clerk",
            Permissions = ["admissions.read", "admissions.allow", "admissions.deny", "admissions.invite"] });
        settings["Instance:Admission"] = "approval";
        settings["Instance:ApprovedSubjects:0"] = "sub-clerk";
        settings["Operator:Subjects:0"] = "sub-legacy";
        await using var factory = new AccountsApiFactory(settings);
        var clerk = new TestUser(factory, "clerk");
        var person = new TestUser(factory, "legacy");
        var provider = new ProviderRequests(factory);
        await clerk.MeAsync();
        Assert.Equal("admission-pending", (await person.Client.GetJsonAsync("/api/me", HttpStatusCode.Forbidden)).Code());
        var manifest = await provider.ManifestAsync(clerk.Sub);
        Assert.DoesNotContain("catalog", manifest);
        Assert.Contains("admissions", manifest);
        var page = await provider.ListAsync(clerk.Sub, "admissions");
        var applicant = page.Items.Single(i => i.Values["subject"] == person.Sub);
        Assert.Equal(applicant.Id, Assert.Single((await provider.ListAsync(clerk.Sub, "admissions", view: "waiting")).Items).Id);
        Assert.Empty((await provider.ListAsync(clerk.Sub, "admissions", view: "decided")).Items);
        Assert.Equal(HttpStatusCode.BadRequest, (await provider.SendAsync(clerk.Sub, "admissions.read", view: "other")).StatusCode);
        var invite = new AdminItem("new", "new", [], ["invite"]);
        var change = Change(applicant);
        Assert.Equal(HttpStatusCode.Conflict, (await provider.SendAsync(clerk.Sub, "admissions.invite",
            Change(invite, new() { ["subject"] = person.Sub }))).StatusCode);
        var result = await provider.SendAsync(clerk.Sub, "admissions.allow", change);
        result.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await provider.SendAsync(clerk.Sub, "admissions.deny", Change(applicant))).StatusCode);
        var me = await person.MeAsync();
        Assert.True(me.GetProperty("accessDelegated").GetBoolean());
        Assert.True(me.GetProperty("operator").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await provider.SendAsync(clerk.Sub, "admissions.allow", change)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await person.Client.GetAsync("/api/operator/admissions")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await person.Client.PostAsJsonAsync("/api/operator/grants", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(person.Sub, "manifest")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await provider.SendAsync(clerk.Sub, "admissions.invite",
            Change(invite, new() { ["subject"] = "sub-guest" }))).StatusCode);
        Assert.Equal("sub-guest", Assert.Single((await provider.ListAsync(clerk.Sub, "admissions", view: "decided")).Items).Values["subject"]);
        Assert.Empty((await provider.ListAsync(clerk.Sub, "admissions", view: "waiting")).Items);
        await new TestUser(factory, "guest").MeAsync();
    }

    [Fact]
    public async Task Scoped_membership_decisions_only_restrict_existing_members()
    {
        var settings = Settings(new AdministrationGrant { Subject = "sub-curator", MemberInstances = ["gallery"],
            Permissions = ["members.read", "members.allow", "members.deny", "members.reset"] });
        await using var factory = new AccountsApiFactory(settings, AccountsApiFactory.Catalog(o =>
        {
            InstanceTests.Instances(o);
            foreach (var product in o.Products.Values) product.OperatorSubjects = [];
        }));
        var curator = new TestUser(factory, "curator");
        var owner = new TestUser(factory, "owner");
        var viewer = new TestUser(factory, "viewer");
        await curator.MeAsync();
        var workspace = (await owner.CreateTeamAsync("New poets")).Str("id");
        await owner.AddMemberAsync(workspace, viewer, "viewer");
        var provider = new ProviderRequests(factory);
        await provider.ManifestAsync(curator.Sub);
        await viewer.Client.PostJsonAsync("/api/me/instance-requests",
            new { instanceId = "gallery", workspaceId = workspace, requestId = Guid.NewGuid() }, HttpStatusCode.Accepted);
        var request = Assert.Single((await provider.ListAsync(curator.Sub, "members")).Items);
        Assert.Equal("pending", request.Values["state"]);
        Assert.Equal("gallery", request.Values["instance"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(curator.Sub, "members.allow",
            Change(request, new() { ["ceiling"] = "admin" }))).StatusCode);
        var allow = Change(request, new() { ["ceiling"] = "viewer" });
        Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(curator.Sub, "members.allow",
            allow with { ItemId = allow.ItemId.Replace("gallery", "poems") })).StatusCode);
        (await provider.SendAsync(curator.Sub, "members.allow", allow)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await provider.SendAsync(curator.Sub, "members.allow", allow)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await provider.SendAsync(curator.Sub, "members.deny", Change(request))).StatusCode);
        var latest = Assert.Single((await provider.ListAsync(curator.Sub, "members", workspace)).Items);
        Assert.Equal("allow", latest.Values["state"]);
        Assert.Equal("viewer", latest.Values["ceiling"]);
        (await provider.SendAsync(curator.Sub, "members.reset", Change(latest))).EnsureSuccessStatusCode();
        var self = Assert.Single((await provider.ListAsync(curator.Sub, "members",
            await curator.PersonalIdAsync() + " " + await curator.AccountIdAsync())).Items);
        Assert.Empty(self.Actions);
        Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(curator.Sub, "members.allow",
            Change(self, new() { ["ceiling"] = "" }))).StatusCode);
        Assert.Empty((await provider.ListAsync(curator.Sub, "members", workspace + " " + await curator.AccountIdAsync())).Items);
    }

    [Fact]
    public async Task Grants_are_instance_bound_versioned_and_never_self_service()
    {
        var settings = Settings(
            new() { Subject = "sub-support", GrantInstances = ["chaox"],
                Permissions = ["entitlements.read", "entitlements.grant", "entitlements.revoke", "entitlements.suspend", "entitlements.resume"] },
            new() { Subject = "sub-lead", GrantInstances = ["chaox"],
                Permissions = ["entitlements.read", "entitlements.override", "entitlements.grant", "entitlements.revoke"] },
            new() { Subject = "sub-other", GrantInstances = ["ayrport"],
                Permissions = ["entitlements.read", "entitlements.grant"] });
        await using var factory = new AccountsApiFactory(settings);
        var support = new TestUser(factory, "support");
        var lead = new TestUser(factory, "lead");
        var other = new TestUser(factory, "other");
        var customer = new TestUser(factory, "reader");
        var workspace = await customer.PersonalIdAsync();
        var own = await support.PersonalIdAsync();
        await lead.MeAsync();
        await other.MeAsync();
        var provider = new ProviderRequests(factory);
        await provider.ManifestAsync(support.Sub);
        async Task<AdminItem> State(string id) => (await provider.ListAsync(support.Sub, "entitlements", id)).Items[0];
        AdminChange Grant(AdminItem row, string? expiry = null) =>
            Change(row, new() { ["profile"] = "pro", ["expiresAt"] = expiry ?? "" });
        var self = await State(own);
        Assert.Empty(self.Actions);
        Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(support.Sub, "entitlements.grant", Grant(self))).StatusCode);
        var initial = await State(workspace);
        var normal = Grant(initial);
        Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(other.Sub, "entitlements.grant", normal)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(support.Sub, "entitlements.override", normal)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await provider.SendAsync(lead.Sub, "entitlements.override", normal)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await provider.SendAsync(support.Sub, "entitlements.grant",
            Change(initial, new() { ["profile"] = "pro", ["expiresAt"] = "", ["override"] = "true" }))).StatusCode);
        var receipt = await provider.SendAsync(support.Sub, "entitlements.grant", normal);
        receipt.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await provider.SendAsync(support.Sub, "entitlements.grant", normal)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await provider.SendAsync(support.Sub, "entitlements.grant",
            normal with { Revision = "tampered" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await provider.SendAsync(support.Sub, "entitlements.grant", Grant(initial))).StatusCode);
        var expiry = factory.Time.GetUtcNow().UtcDateTime.AddDays(1).ToString("O");
        (await provider.SendAsync(lead.Sub, "entitlements.override", Grant(await State(workspace), expiry))).EnsureSuccessStatusCode();
        var overriding = await State(workspace);
        provider.ConsoleGrants[lead.Sub] = ["entitlements.read", "entitlements.grant", "entitlements.revoke"];
        var limited = (await provider.ListAsync(lead.Sub, "entitlements", workspace)).Items[0];
        Assert.Empty(limited.Actions);
        Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(lead.Sub, "entitlements.grant", Grant(limited))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(lead.Sub, "entitlements.revoke", Change(limited))).StatusCode);
        Assert.DoesNotContain("revoke", overriding.Actions);
        Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(support.Sub, "entitlements.revoke", Change(overriding))).StatusCode);
        (await provider.SendAsync(support.Sub, "entitlements.suspend", Change(overriding))).EnsureSuccessStatusCode();
        var held = await State(workspace);
        Assert.Contains("suspended", held.Values["state"]);
        (await provider.SendAsync(support.Sub, "entitlements.resume", Change(held))).EnsureSuccessStatusCode();
        factory.Time.Advance(TimeSpan.FromDays(2));
        Assert.Equal("Default", (await State(workspace)).Values["state"]);
        Assert.Equal(["instance"], (await provider.ListAsync(support.Sub, "entitlements", workspace, "access")).Items
            .Select(i => i.Values["profiles"] == "History" ? "history" : "instance"));
        Assert.Equal(4, (await provider.ListAsync(support.Sub, "entitlements", workspace, "history")).Items
            .Count(i => i.Values["profiles"] == "History"));
        Assert.Equal(5, (await provider.ListAsync(support.Sub, "entitlements", workspace)).Items.Length);
        Assert.Single((await provider.ListAsync(other.Sub, "entitlements", workspace)).Items);
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var history = await db.OperatorDecisions.Where(d => d.Target == workspace).ToListAsync();
            Assert.Equal(4, history.Count);
            Assert.All(history, entry => Assert.NotNull(entry.ReviewFingerprint));
            Assert.Single(history, e => e.Override && e.ExpiresAt.HasValue);
        });
    }
}
