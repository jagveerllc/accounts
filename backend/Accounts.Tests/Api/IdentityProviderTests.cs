using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Accounts.Application.Administration;
using Accounts.Application.Common;
using Accounts.Domain.Invitations;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

public sealed class IdentityProviderTests
{
    private static Dictionary<string, string?> Settings()
    {
        static AdministrationGrant Grant(string name) => new()
        {
            Subject = "sub-" + name,
            Permissions = ["profiles.read", "profiles.clear", "profiles.hide", "profiles.restore", "profiles.reserve",
                "profiles.reclaim", "profiles.release", "profiles.approve", "profiles.reject", "invitations.read", "invitations.reinstate",
                "invitations.approve", "invitations.reject"]
        };
        var settings = ProviderRequests.Settings(Grant("clerk"), Grant("lead"), Grant("owner"));
        settings["Administration:ManageIdentity"] = "true";
        settings["Operator:Subjects:0"] = "sub-clerk";
        return settings;
    }

    private static AdminChange Change(AdminItem item, Dictionary<string, string>? values = null) =>
        new(item.Id, item.Revision, "Reviewed under policy", Guid.NewGuid(), values);

    [Fact]
    public async Task Approval_requires_the_operation_in_both_grants_and_a_current_proposal()
    {
        await using var factory = new AccountsApiFactory(Settings());
        var owner = new TestUser(factory, "owner");
        var clerk = new TestUser(factory, "clerk");
        var lead = new TestUser(factory, "lead");
        var id = await owner.PersonalIdAsync();
        await clerk.MeAsync();
        await lead.MeAsync();
        var api = new ProviderRequests(factory);
        await api.ManifestAsync(lead.Sub);
        api.IncludeGrants = false;
        Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync(lead.Sub, "profiles.read")).StatusCode);
        api.IncludeGrants = true;
        api.ConsoleGrants[lead.Sub] = ["profiles.read", "profiles.approve", "profiles.reject"];
        async Task<AdminItem> Find(string key) => (await api.ListAsync(lead.Sub, "profiles", id)).Items.Single(i => i.Id == key);
        async Task<string> Request()
        {
            var change = Change(await Find(id));
            (await api.SendAsync(clerk.Sub, "profiles.hide", change)).EnsureSuccessStatusCode();
            return change.RequestId.ToString("N");
        }
        var first = await Find(await Request());
        Assert.DoesNotContain("approve", first.Actions);
        Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync(lead.Sub, "profiles.approve", Change(first))).StatusCode);
        var limited = api.ConsoleGrants[lead.Sub];
        api.ConsoleGrants[lead.Sub] = ["profiles.approve", "profiles.hide"];
        Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync(lead.Sub, "profiles.approve", Change(first))).StatusCode);
        api.ConsoleGrants[lead.Sub] = limited;
        (await api.SendAsync(lead.Sub, "profiles.reject", Change(first))).EnsureSuccessStatusCode();

        api.ConsoleGrants[lead.Sub] = [.. api.ConsoleGrants[lead.Sub], "profiles.hide"];
        var second = await Find(await Request());
        Assert.Contains("approve", second.Actions);
        api.ConsoleGrants[clerk.Sub] = ["profiles.read"];
        Assert.DoesNotContain("approve", (await Find(second.Id)).Actions);
        Assert.Equal(HttpStatusCode.Conflict, (await api.SendAsync(lead.Sub, "profiles.approve", Change(second))).StatusCode);
        (await api.SendAsync(lead.Sub, "profiles.reject", Change(second))).EnsureSuccessStatusCode();
        Assert.Equal("Visible", (await Find(id)).Values["state"]);
    }

    [Fact]
    public async Task A_sole_operator_decides_in_one_step_about_themselves_too()
    {
        var settings = ProviderRequests.Settings(new AdministrationGrant
        {
            Subject = "sub-lead", Permissions = ["profiles.read", "profiles.hide", "profiles.approve", "profiles.reject"]
        });
        settings["Administration:ManageIdentity"] = settings["Administration:SoleOperator"] = "true";
        await using var factory = new AccountsApiFactory(settings);
        var owner = new TestUser(factory, "owner");
        var lead = new TestUser(factory, "lead");
        await lead.MeAsync();
        var api = new ProviderRequests(factory);
        var manifest = await api.ManifestAsync(lead.Sub);
        Assert.DoesNotContain("\"requests\"", manifest);
        using (var document = JsonDocument.Parse(manifest))
            Assert.DoesNotContain(document.RootElement.GetProperty("resources").EnumerateArray()
                .Single(r => r.GetProperty("id").GetString() == "profiles").GetProperty("actions").EnumerateArray(),
                a => a.GetProperty("id").GetString() == "approve");
        async Task<AdminItem> Find(string target, string key) =>
            (await api.ListAsync(lead.Sub, "profiles", target)).Items.Single(i => i.Id == key);

        foreach (var profile in new[] { await owner.PersonalIdAsync(), await lead.PersonalIdAsync() })
        {
            var request = Change(await Find(profile, profile));
            (await api.SendAsync(lead.Sub, "profiles.hide", request)).EnsureSuccessStatusCode();
            Assert.NotEqual("Visible", (await Find(profile, profile)).Values["state"]);
            Assert.Equal(profile, Assert.Single((await api.ListAsync(lead.Sub, "profiles", profile, "records")).Items).Id);
            var past = Assert.Single((await api.ListAsync(lead.Sub, "profiles", profile, "history")).Items).Values;
            Assert.Equal(("Done", "Suspend profile", request.Reason), (past["state"], past["operation"], past["reason"]));
            // Without the reason that a suspension needs, and with a permission that only counts with a second operator.
            Assert.Equal(HttpStatusCode.BadRequest, (await api.SendAsync(lead.Sub, "profiles.hide",
                Change(await Find(profile, profile)) with { Reason = " " })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await api.SendAsync(lead.Sub, "profiles.approve", request)).StatusCode);
        }

        AdministrationOptions Options(Action<AdministrationOptions> change)
        {
            var options = new AdministrationOptions
            {
                Enabled = true, ManageIdentity = true, SoleOperator = true, SigningKey = settings["Administration:SigningKey"]!,
                Grants = [new() { Subject = "sub-lead", Permissions = ["profiles.read"] }]
            };
            change(options);
            return options;
        }
        Assert.True(Options(_ => { }).Valid());
        Assert.False(Options(o => o.Grants = [.. o.Grants, new() { Subject = "sub-clerk", Permissions = ["profiles.read"] }]).Valid());
        Assert.True(Options(o => o.ManageMarketplace = true).Valid());
        Assert.True(Options(o => o.Catalog.Environment = "production").Valid());
        Assert.False(new AdministrationOptions { SoleOperator = true }.Valid());
    }

    [Fact]
    public async Task Independent_approvals_use_current_identity_and_only_clear_requested_fields()
    {
        await using var factory = new AccountsApiFactory(Settings());
        var owner = new TestUser(factory, "owner");
        var clerk = new TestUser(factory, "clerk");
        var lead = new TestUser(factory, "lead");
        var id = await owner.PersonalIdAsync();
        var profile = "/api/profiles/" + id;
        await clerk.MeAsync();
        await lead.MeAsync();
        var api = new ProviderRequests(factory);
        await api.ManifestAsync(lead.Sub);
        async Task<AdminItem> Target() =>
            (await api.ListAsync(clerk.Sub, "profiles", id)).Items.Single(i => i.Id == id);
        async Task<AdminChange> Request(string action, Dictionary<string, string>? values = null)
        {
            (await api.SendAsync(clerk.Sub, "profiles." + action, Change(await Target(), values))).EnsureSuccessStatusCode();
            return Change((await api.ListAsync(lead.Sub, "profiles", id)).Items.Single(i =>
                i.Values["kind"] == "Request" && i.Actions.Contains("approve")));
        }
        async Task Apply(string action, Dictionary<string, string>? values = null)
        {
            var decision = await Request(action, values);
            (await api.SendAsync(lead.Sub, "profiles.approve", decision)).EnsureSuccessStatusCode();
            (await api.SendAsync(lead.Sub, "profiles.approve", decision)).EnsureSuccessStatusCode();
        }
        const string old = "/api/moderation/profiles/";
        Assert.Equal(HttpStatusCode.NotFound, (await clerk.Client.PutAsJsonAsync(old + id, new { hidden = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clerk.Client.PostAsJsonAsync(old + id + "/clear", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync(owner.Sub, "profiles.hide", Change(await Target()))).StatusCode);
        await owner.Client.PutJsonAsync(profile, new { name = "Ada", bio = "One" }, HttpStatusCode.OK);
        var stale = await Request("clear", new() { ["field"] = "bio" });
        Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync(clerk.Sub, "profiles.approve", stale)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync(owner.Sub, "profiles.approve", stale)).StatusCode);
        await owner.Client.PutJsonAsync(profile, new { name = "Ada", bio = "Two" }, HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.Conflict, (await api.SendAsync(lead.Sub, "profiles.approve", stale)).StatusCode);
        foreach (var actor in new[] { owner.Sub, clerk.Sub })
            Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync(actor, "profiles.reject", stale)).StatusCode);
        (await api.SendAsync(lead.Sub, "profiles.reject", stale)).EnsureSuccessStatusCode();
        await Apply("clear", new() { ["field"] = "bio" });
        var card = await owner.Client.GetJsonAsync(profile);
        Assert.Equal("Ada", card.Str("name"));
        Assert.Null(card.Str("bio"));
        const string handle = "chaox-press";
        await clerk.ChangeHandleAsync(await clerk.PersonalIdAsync(), handle, HttpStatusCode.BadRequest);
        await Apply("reserve", new() { ["handle"] = handle });
        await lead.ChangeHandleAsync(await lead.PersonalIdAsync(), handle, HttpStatusCode.BadRequest);
        await owner.ChangeHandleAsync(id, handle);
        await Apply("reclaim", new() { ["index"] = "0" });
        Assert.DoesNotContain(handle, (await Target()).Values["details"]);
        await Apply("hide");
        Assert.Equal("Accounts hold", (await Target()).Values["state"]);
        var choices = (await clerk.Client.GetJsonAsync("/api/moderation/cases?closed=true")).GetProperty("items");
        var caseId = Assert.Single(choices.EnumerateArray()).Str("id");
        var detail = await clerk.Client.GetJsonAsync("/api/moderation/cases/" + caseId);
        Assert.True(detail.GetProperty("identityDelegated").GetBoolean());
        await clerk.Client.PutJsonAsync("/api/moderation/cases/" + caseId,
            new { hidden = false, version = detail.Str("version"), reason = "Legacy bypass" }, HttpStatusCode.Forbidden);
        await Apply("restore");
        Assert.Equal("Visible", (await Target()).Values["state"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handle_release_requires_recent_review_of_a_never_exposed_name(bool published)
    {
        await using var factory = new AccountsApiFactory(Settings());
        var owner = new TestUser(factory, "owner");
        var clerk = new TestUser(factory, "clerk");
        var lead = new TestUser(factory, "lead");
        const string handle = "unused-pen-name";
        var id = await owner.WithHandleAsync(handle);
        await clerk.MeAsync();
        await lead.MeAsync();
        var api = new ProviderRequests(factory);
        await api.ManifestAsync(lead.Sub);
        if (published)
            await factory.ClientFor(TestTokens.Service("caxadia-service")).PostJsonAsync(
                "/v1/profiles", new { ids = new[] { id } }, HttpStatusCode.OK);
        var target = (await api.ListAsync(clerk.Sub, "profiles", id)).Items.Single(i => i.Id == id);
        var reclaim = Change(target, new() { ["index"] = "0" });
        (await api.SendAsync(clerk.Sub, "profiles.reclaim", reclaim)).EnsureSuccessStatusCode();
        async Task<AdminChange> Pending(string query) => Change((await api.ListAsync(lead.Sub, "profiles", query))
            .Items.Single(i => i.Actions.Contains("approve")));
        (await api.SendAsync(lead.Sub, "profiles.approve", await Pending(id))).EnsureSuccessStatusCode();
        var lookup = $"release-{reclaim.RequestId:N}";
        Assert.Empty((await api.ListAsync(lead.Sub, "profiles", lookup)).Items);
        factory.Time.Advance(TimeSpan.FromDays(31));
        var rows = (await api.ListAsync(lead.Sub, "profiles", lookup)).Items;
        if (published)
        {
            Assert.Empty(rows);
            return;
        }
        var request = Change(Assert.Single(rows));
        Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync(owner.Sub, "profiles.release", request)).StatusCode);
        (await api.SendAsync(clerk.Sub, "profiles.release", request)).EnsureSuccessStatusCode();
        (await api.SendAsync(lead.Sub, "profiles.approve", await Pending(lookup))).EnsureSuccessStatusCode();
        await new TestUser(factory, "newcomer").WithHandleAsync(handle);
    }

    [Fact]
    public async Task Invitation_reinstatement_requires_a_current_verified_opt_in_and_two_other_people()
    {
        await using var factory = new AccountsApiFactory(Settings());
        var owner = new TestUser(factory, "owner");
        var clerk = new TestUser(factory, "clerk");
        var lead = new TestUser(factory, "lead");
        var id = await owner.AccountIdAsync();
        await clerk.MeAsync();
        await lead.MeAsync();
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var now = factory.Time.GetUtcNow().UtcDateTime;
            var row = InvitedAddress.Create(sp.GetRequiredService<PrivacyHashes>().Invitation(owner.Email)[0], "test-link", now);
            row.Invite(now);
            row.Block(now);
            db.InvitedAddresses.Add(row);
            await db.SaveChangesAsync();
        });
        var api = new ProviderRequests(factory);
        await api.ManifestAsync(lead.Sub);
        const string path = "/api/me/invitation-consent";
        Assert.Equal("blocked", (await owner.MeAsync()).Str("invitationConsent"));
        await owner.SignedInAt(null).PostJsonAsync(path, new { request = true }, HttpStatusCode.Forbidden);
        Assert.Empty((await api.ListAsync(clerk.Sub, "invitations")).Items);
        async Task<AdminChange> Request()
        {
            await owner.Client.PostJsonAsync(path, new { request = true }, HttpStatusCode.OK);
            Assert.Equal("requested", (await owner.MeAsync()).Str("invitationConsent"));
            var row = (await api.ListAsync(clerk.Sub, "invitations")).Items.Single(i => i.Id == id);
            Assert.DoesNotContain(owner.Email, row.Values["details"]);
            Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync(owner.Sub, "invitations.reinstate", Change(row))).StatusCode);
            (await api.SendAsync(clerk.Sub, "invitations.reinstate", Change(row))).EnsureSuccessStatusCode();
            return Change((await api.ListAsync(lead.Sub, "invitations")).Items.Single(i => i.Actions.Contains("approve")));
        }
        var first = await Request();
        await owner.Client.PostJsonAsync(path, new { request = false }, HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.Conflict, (await api.SendAsync(lead.Sub, "invitations.approve", first)).StatusCode);
        var second = await Request();
        (await api.SendAsync(lead.Sub, "invitations.approve", second)).EnsureSuccessStatusCode();
        Assert.False((await owner.MeAsync()).TryGetProperty("invitationConsent", out _));
        var preferences = (await owner.Client.GetJsonAsync("/api/account/export")).GetProperty("invitationPreferences");
        Assert.Equal(4, preferences.GetArrayLength());
        Assert.Contains(preferences.EnumerateArray(), i => i.Str("status") == "withdrawn");
        Assert.Contains(preferences.EnumerateArray(), i => i.Str("status") == "approved");
        Assert.DoesNotContain("Reviewed under policy", preferences.GetRawText());
        await factory.WithScopeAsync(async sp =>
        {
            var row = await sp.GetRequiredService<AccountsDbContext>().InvitedAddresses.SingleAsync();
            Assert.Null(row.BlockedAt);
            Assert.Equal(1, row.InvitedThatDay);
            Assert.Null(row.Reinstatement);
            Assert.Equal("test-link", row.UnsubscribeToken);
        });
    }
}
