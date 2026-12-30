using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Accounts.Application.Profiles;
using Accounts.Domain.Common;
using Accounts.Infrastructure.Persistence;
using Accounts.Infrastructure.Profiles;
using Accounts.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

public sealed class ProfileSupportTests
{
    private static readonly string ServiceKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    private static readonly string OwnerKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    private static readonly string ReviewerKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    private static readonly Guid Epoch = Guid.NewGuid();
    private static readonly DateTime At = DateTime.UtcNow;

    private static Dictionary<string, string?> Settings() => new()
    {
        ["ProfileSupport:Enabled"] = "true", ["ProfileSupport:ServiceKey"] = ServiceKey,
        ["ProfileSupport:SubjectProducts:0"] = "ayrport",
        ["ProfileSupport:Origin"] = "https://support.test", ["ProfileSupport:OwnerKey"] = OwnerKey,
        ["App:ProductLinks:caxadia:AppUrl"] = "https://app.caxadia.test",
        ["App:ProductLinks:ayrport:AppUrl"] = "https://app.ayrport.test",
        ["Operator:Subjects:0"] = "sub-moderator"
    };

    private static AccountsApiFactory Factory(FakeHttpMessageHandler handler, string? connection = null) =>
        new(Settings(), services =>
        {
            services.AddHttpClient(ProfileSupportClient.Name).ConfigurePrimaryHttpMessageHandler(() => handler);
            AccountsApiFactory.FreeMemberLimit(10)(services);
            AccountsApiFactory.Catalog(c => (c.Products["caxadia"].Tiers["free"].Features ??= []).Add("agent_members"))(services);
        }, connection);

    private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };

    private static Task<bool> Sync(AccountsApiFactory factory) =>
        factory.WithScopeAsync(sp => sp.GetRequiredService<ProfileRestrictionProcessor>().RunAsync(CancellationToken.None));

    private static Task<JsonElement> Events(HttpClient app, long after = 0) =>
        app.GetJsonAsync("/v1/report-decisions?after=" + after);

    [Fact]
    public async Task Only_the_correct_queue_can_confirm_a_subsequent_account_and_issuer_deletion()
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var settings = new Dictionary<string, string?> { ["ProfileSupport:DeletionReceiptKey"] = key };
        await using var factory = new AccountsApiFactory(settings);
        var person = new TestUser(factory, "rita");
        await person.MeAsync();
        var client = factory.CreateClient();
        var now = factory.Time.GetUtcNow();
        var request = new { caseId = Guid.NewGuid(), verificationRevision = 3, subject = person.Sub, receivedAt = now.AddHours(-1) };
        const string path = "/internal/privacy/v1/accounts/account-deletion/status";
        client.DefaultRequestHeaders.Add("X-Processor-Key", OwnerKey);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(path, request)).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Processor-Key");
        client.DefaultRequestHeaders.Add("X-Processor-Key", key);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(path.Replace("accounts/", "east/"), request)).StatusCode);
        async Task<JsonElement> Check() => await client.PostJsonAsync(path, request, HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, new
        {
            request.caseId, request.subject, request.receivedAt, verificationRevision = "3"
        })).StatusCode);
        var pending = await Check();
        Assert.Equal("pending", pending.Str("status"));
        Assert.Equal(JsonValueKind.Null, pending.GetProperty("receipt").ValueKind);
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var account = await db.Accounts.SingleAsync(a => a.Sub == person.Sub);
            account.MarkDeleted(now.UtcDateTime);
            db.AccountDeletions.Add(Accounts.Domain.Accounts.AccountDeletion.For(account, now.UtcDateTime));
            await db.SaveChangesAsync();
            return true;
        });
        Assert.Equal("pending", (await Check()).Str("status"));
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            (await db.AccountDeletions.SingleAsync()).IdentityDeleted(now.UtcDateTime);
            await db.SaveChangesAsync();
            return true;
        });
        var done = await Check();
        Assert.Equal(6, done.EnumerateObject().Count());
        Assert.Equal("accounts", done.Str("instance"));
        Assert.Equal("account-deletion", done.Str("processor"));
        Assert.Equal("fulfilled", done.Str("status"));
        Assert.Equal(64, done.Str("receipt").Length);
        Assert.DoesNotContain(person.Sub, done.GetRawText());
        Assert.Equal(done.Str("receipt"), (await Check()).Str("receipt"));
        Assert.Equal("pending", (await client.PostJsonAsync(path, request with { receivedAt = now.AddDays(1) }, HttpStatusCode.OK)).Str("status"));
        client.DefaultRequestHeaders.Add("Origin", "https://browser.example.org");
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(path, request)).StatusCode);
        Assert.False(new ProfileSupportOptions { DeletionReceiptKey = key }.Valid(" " + key + "\n"));
        Assert.False(new ProfileSupportOptions { DeletionReceiptKey = key, OwnerKey = key }.Valid(null));
    }

    [Fact]
    public async Task Team_ownership_verification_is_separate_from_reporting_and_never_returns_member_details()
    {
        var settings = new Dictionary<string, string?>
            { ["ProfileSupport:OwnerKey"] = OwnerKey, ["ProfileSupport:ReviewerKey"] = ReviewerKey };
        await using var factory = new AccountsApiFactory(settings, AccountsApiFactory.FreeMemberLimit(10));
        var owner = new TestUser(factory, "creator");
        var other = new TestUser(factory, "admin");
        var team = (await owner.CreateTeamAsync("Readers")).Str("id");
        var member = new TestUser(factory, "member");
        await owner.AddMemberAsync(team, other, "admin");
        await owner.AddMemberAsync(team, member, "member");
        const string path = "/internal/support/v1/accounts/owns";
        const string listing = "/internal/support/v1/accounts/owned";
        var client = factory.CreateClient();
        var request = new { workspaceId = team, subject = owner.Sub };
        client.DefaultRequestHeaders.Add("X-Instance-Key", ServiceKey);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(path, request)).StatusCode);
        var firstPage = new { subject = owner.Sub, workspaceId = (string?)null };
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(listing, firstPage)).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Instance-Key");
        client.DefaultRequestHeaders.Add("X-Instance-Key", OwnerKey);
        var owned = await client.PostJsonAsync(listing, firstPage, HttpStatusCode.OK);
        Assert.Equal(2, owned.EnumerateObject().Count());
        Assert.False(owned.GetProperty("more").GetBoolean());
        var ids = owned.GetProperty("ids").EnumerateArray().Select(row => row.GetString()).ToArray();
        Assert.Contains(team, ids);
        Assert.Contains(await owner.PersonalIdAsync(), ids);
        var byAdmin = await client.PostJsonAsync(listing, firstPage with { subject = other.Sub }, HttpStatusCode.OK);
        Assert.Contains(team, byAdmin.ToString());
        Assert.DoesNotContain(team, (await client.PostJsonAsync(listing, firstPage with { subject = member.Sub }, HttpStatusCode.OK)).ToString());
        var after = await client.PostJsonAsync(listing, firstPage with { workspaceId = ids.Last() }, HttpStatusCode.OK);
        Assert.Empty(after.GetProperty("ids").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(path.Replace("accounts", "other"), request)).StatusCode);
        Assert.Equal("{\"owner\":true}", (await client.PostJsonAsync(path, request, HttpStatusCode.OK)).GetRawText());
        Assert.Equal("{\"owner\":true}", (await client.PostJsonAsync(path, request with { subject = other.Sub }, HttpStatusCode.OK)).GetRawText());
        Assert.Equal("{\"owner\":false}", (await client.PostJsonAsync(path, request with { subject = member.Sub }, HttpStatusCode.OK)).GetRawText());
        Assert.False((await client.PostJsonAsync(path,
            request with { workspaceId = await other.PersonalIdAsync() }, HttpStatusCode.OK)).GetProperty("owner").GetBoolean());
        Assert.True((await client.PostJsonAsync(path,
            request with { workspaceId = await owner.PersonalIdAsync() }, HttpStatusCode.OK)).GetProperty("owner").GetBoolean());
        const string check = "/internal/support/v1/accounts/independent";
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(check, request)).StatusCode);
        var reviewer = new TestUser(factory, "reviewer");
        await reviewer.MeAsync();
        var staff = factory.CreateClient();
        staff.DefaultRequestHeaders.Add("X-Instance-Key", ReviewerKey);
        Assert.Equal(HttpStatusCode.NotFound, (await staff.PostAsJsonAsync(path, request)).StatusCode);
        Assert.Equal("{\"independent\":true}", (await staff.PostJsonAsync(check,
            request with { subject = reviewer.Sub }, HttpStatusCode.OK)).GetRawText());
        foreach (var subject in new[] { owner.Sub, other.Sub, "unknown" })
            Assert.False((await staff.PostJsonAsync(check, request with { subject = subject }, HttpStatusCode.OK)).GetProperty("independent").GetBoolean());
        Assert.False((await staff.PostJsonAsync(check, request with { subject = reviewer.Sub,
            workspaceId = Ids.New(Ids.Workspace, DateTimeOffset.UtcNow) }, HttpStatusCode.OK)).GetProperty("independent").GetBoolean());
        client.DefaultRequestHeaders.Add("Origin", "https://browser.test");
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(path, request)).StatusCode);
    }

    [Fact]
    public async Task A_notice_emails_the_people_it_names_without_saying_what_the_case_is_about()
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var settings = new Dictionary<string, string?>
        {
            ["ProfileSupport:DispatchKey"] = key, ["ProfileSupport:ConsoleOrigin"] = "https://console.test",
            ["ProfileSupport:PublicOrigin"] = "https://support.test"
        };
        await using var factory = new AccountsApiFactory(settings, AccountsApiFactory.FreeMemberLimit(10));
        factory.Time.SetUtcNow(new DateTimeOffset(2030, 1, 1, 10, 20, 0, TimeSpan.Zero));
        var (reviewer, owner, admin, viewer, asker) = (new TestUser(factory, "reviewer"), new TestUser(factory, "owner"),
            new TestUser(factory, "admin"), new TestUser(factory, "viewer"), new TestUser(factory, "asker"));
        await reviewer.MeAsync();
        await asker.MeAsync();
        var team = (await owner.CreateTeamAsync("Readers")).Str("id");
        await owner.AddMemberAsync(team, admin, "admin");
        await owner.AddMemberAsync(team, viewer, "viewer");
        await factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().NotificationEmails.ExecuteDeleteAsync());

        async Task<HttpStatusCode> Send(string topic, (string Subject, string Audience)[] people, Guid? id = null, string? secret = null)
        {
            var notice = id ?? Guid.NewGuid();
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Dispatch-Key", secret ?? key);
            client.DefaultRequestHeaders.Add("Idempotency-Key", notice.ToString("D"));
            return (await client.PostAsJsonAsync("/internal/support/v1/accounts/notices", new
            {
                id = notice, caseId = Guid.NewGuid(), revision = 1, instance = "ayrport", topic, createdAt = DateTime.UtcNow,
                recipients = people.Select(p => new { subject = p.Subject, audience = p.Audience })
            })).StatusCode;
        }
        // Who gets what since the last question, and when it goes out.
        var seen = 0L;
        Task<string[]> Queued() => factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var rows = await db.NotificationEmails.Where(e => e.Id > seen).OrderBy(e => e.Id)
                .Join(db.Accounts, e => e.AccountId, a => a.Id, (e, a) => new { Email = e, a.Sub }).ToListAsync();
            if (rows.Count > 0) seen = rows[^1].Email.Id;
            return rows.Select(r => $"{r.Sub} {r.Email.Kind} {r.Email.Product} {r.Email.NextAttemptAt:HH:mm} " +
                JsonDocument.Parse(r.Email.Content!).RootElement.GetProperty("Action").Str("Url")).ToArray();
        });
        var staff = new[] { (reviewer.Sub, "staff") };

        Assert.Equal(HttpStatusCode.NotFound, await Send("urgent", staff, secret: OwnerKey));
        Assert.Equal(HttpStatusCode.BadRequest, await Send("urgent", [(reviewer.Sub, "everybody")]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Send("urgent", [("nobody", "staff")]));
        Assert.Empty(await Queued());

        // Urgent ones each at once. The others at most once an hour, with none left out.
        var repeated = Guid.NewGuid();
        string[] topics = ["routine", "reply", "specialist", "urgent", "overdue-privacy"];
        foreach (var topic in topics) Assert.Equal(HttpStatusCode.NoContent, await Send(topic, staff));
        for (var i = 0; i < 2; i++) Assert.Equal(HttpStatusCode.NoContent, await Send("deputy", staff, repeated));
        Assert.Equal(new[] { "10:20", "11:00", "10:20", "10:20", "10:20" }
            .Select(at => $"{reviewer.Sub} AppNotice accounts {at} https://console.test"), await Queued());

        Assert.Equal(HttpStatusCode.NoContent, await Send("response", [("workspace/" + team, "owner"), (asker.Sub, "applicant")]));
        var told = await Queued();
        Assert.Equal(new[] { $"{admin.Sub} AppNotice", $"{asker.Sub} AppActivity", $"{owner.Sub} AppNotice" }
            .Select(who => $"{who} ayrport 10:20 https://support.test"), told.Order());
        // A Team's representative may also be the applicant. Deliver one required owner notice, even on a retry.
        var overlapping = Guid.NewGuid();
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.NoContent, await Send("response",
                [(admin.Sub, "applicant"), ("workspace/" + team, "owner"), (owner.Sub, "owner")], overlapping));
        Assert.Equal(new[] { admin.Sub, owner.Sub }.Select(who => $"{who} AppNotice ayrport 10:20 https://support.test"),
            (await Queued()).Order());
        Assert.Equal(HttpStatusCode.NoContent, await Send("response", []));
        Assert.Empty(await Queued());

        ProfileSupportOptions Options(string? dispatch, string? console, string? portal) =>
            new() { DispatchKey = dispatch, ConsoleOrigin = console, PublicOrigin = portal, OwnerKey = OwnerKey };
        Assert.True(Options(key, "https://console.test", "https://support.test").Valid(null));
        Assert.False(Options(key, null, "https://support.test").Valid(null));
        Assert.False(Options(key, "https://console.test/", "https://support.test").Valid(null));
        Assert.False(Options(OwnerKey, "https://console.test", "https://support.test").Valid(null));
        Assert.False(Options(null, "https://console.test", null).Valid(null));
    }

    [Fact]
    public async Task Forwards_only_after_current_member_and_agent_checks_without_storing_cases_or_images()
    {
        var ticket = Guid.NewGuid();
        var offline = false;
        var remote = new FakeHttpMessageHandler(request =>
        {
            Assert.Equal("https://support.test/internal/support/v1/accounts/reports", request.RequestUri!.AbsoluteUri);
            Assert.Equal(ServiceKey, Assert.Single(request.Headers.GetValues("X-Instance-Key")));
            Assert.Null(request.Headers.Authorization);
            return offline ? new(HttpStatusCode.ServiceUnavailable) : Json(new { id = ticket });
        });
        await using var factory = Factory(remote);
        var owner = new TestUser(factory, "author");
        var reporter = new TestUser(factory, "reporter");
        var reader = new TestUser(factory, "reader");
        await reporter.MeAsync();
        var personal = await owner.PersonalIdAsync();
        var team = (await owner.CreateTeamAsync("Fiction")).Str("id");
        await owner.AddMemberAsync(team, reader, "viewer");
        var app = factory.ClientFor(TestTokens.Service("caxadia-service"));
        var agent = (await app.PostJsonAsync($"/v1/workspaces/{team}/agents",
            new { product = "caxadia", actorSub = owner.Sub, agentRef = "scout", name = "Scout", role = "viewer" },
            HttpStatusCode.Created)).GetProperty("agent").Str("agentId");
        var item = new { kind = "profile", id = personal, version = "1", title = "Public name",
            context = "private context", url = "https://app.caxadia.test/u/reader" };
        var input = new { item, reporter = reporter.Sub, requestId = Guid.NewGuid(), category = "spam" };
        var report = await app.PostJsonAsync("/v1/reports", input, HttpStatusCode.Created);
        Assert.Equal(ticket.ToString("D"), report.Str("id"));
        Assert.Equal(owner.Sub, JsonDocument.Parse(remote.RequestBodies[0]).RootElement.Str("author"));
        var copy = JsonDocument.Parse(remote.RequestBodies[0]).RootElement.GetProperty("copy");
        Assert.Equal(("private context", item.url), (copy.Str("context"), copy.Str("url")));
        Assert.Equal("own-content", (await app.PostJsonAsync("/v1/reports", input with { reporter = owner.Sub }, HttpStatusCode.BadRequest)).Code());
        var agentItem = item with { kind = "agent", id = agent };
        Assert.Equal("own-content", (await app.PostJsonAsync("/v1/reports",
            input with { item = agentItem, reporter = reader.Sub }, HttpStatusCode.BadRequest)).Code());
        var other = factory.ClientFor(TestTokens.Service("ayrport-service"));
        Assert.Equal("unknown-person", (await other.PostJsonAsync("/v1/reports", input with
            { item = agentItem with { url = "https://app.ayrport.test/a/1" } }, HttpStatusCode.BadRequest)).Code());
        Assert.Single(remote.Requests);
        await app.PostJsonAsync("/v1/reports", input with { item = agentItem, requestId = Guid.NewGuid() }, HttpStatusCode.Created);
        Assert.Equal("workspace/" + team, JsonDocument.Parse(remote.RequestBodies[1]).RootElement.Str("author"));
        offline = true;
        Assert.Equal("support-unavailable", (await app.PostJsonAsync("/v1/reports", input, HttpStatusCode.ServiceUnavailable)).Code());
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            Assert.False(await db.ReportCases.AnyAsync());
            Assert.False(await db.Reports.AnyAsync());
            Assert.False(await db.ReportImages.AnyAsync());
        });
    }

    [Fact]
    public Task Projected_and_local_restrictions_share_a_monotonic_feed() => ProjectionAsync(null);

    [PostgresFact]
    public async Task Projected_and_local_restrictions_share_a_postgres_sequence()
    {
        await using var db = TemporaryDatabase.Create();
        await ProjectionAsync(db.ConnectionString);
    }

    private static async Task ProjectionAsync(string? connection)
    {
        VisibilityPage page = new(Epoch, 0, []);
        var failAck = true;
        var acknowledgements = 0;
        var remote = new FakeHttpMessageHandler(request =>
        {
            Assert.Equal(ServiceKey, Assert.Single(request.Headers.GetValues("X-Instance-Key")));
            if (request.Method == HttpMethod.Get) return Json(page);
            Assert.EndsWith("/acknowledge", request.RequestUri!.AbsolutePath);
            acknowledgements++;
            return failAck ? new(HttpStatusCode.ServiceUnavailable) : Json(new { epoch = Epoch, acknowledged = page.Position });
        });
        await using var factory = Factory(remote, connection);
        var user = new TestUser(factory, "writer");
        var mod = new TestUser(factory, "moderator");
        var personal = await user.PersonalIdAsync();
        await mod.MeAsync();
        var app = factory.ClientFor(TestTokens.Service("caxadia-service"));
        var other = factory.ClientFor(TestTokens.Service("ayrport-service"));
        await app.PostJsonAsync("/v1/profiles", new { ids = new[] { personal } }, HttpStatusCode.OK);
        page = new(Epoch, 1, [new(1, personal, "profile", "one", true, At)]);
        await Assert.ThrowsAsync<ProfileSupportUnavailable>(() => Sync(factory));
        var hidden = Assert.Single((await Events(other)).GetProperty("events").EnumerateArray());
        Assert.True(hidden.GetProperty("hidden").GetBoolean());
        Assert.Equal(user.Sub, hidden.Str("sub"));
        var minimal = Assert.Single((await Events(app)).GetProperty("events").EnumerateArray());
        Assert.False(minimal.TryGetProperty("sub", out _));
        Assert.Equal(personal, minimal.Str("itemId"));
        var first = hidden.GetProperty("id").GetInt64();
        Assert.True((await app.GetJsonAsync("/v1/profile-changes?after=0")).GetProperty("events").EnumerateArray()
            .Single(e => e.Str("profileId") == personal).GetProperty("profile").GetProperty("hidden").GetBoolean());
        Assert.Equal("profile-hidden", (await user.Client.PostJsonAsync("/api/workspaces",
            new { name = "Blocked", slug = "blocked" }, HttpStatusCode.Forbidden)).Code());

        failAck = false;
        page = new(Epoch, 1, []);
        Assert.False(await Sync(factory));
        Assert.Equal(2, acknowledgements);
        Assert.Empty((await Events(app, first)).GetProperty("events").EnumerateArray());
        page = new(Guid.NewGuid(), 2, [new(2, personal, "profile", "two", false, At)]);
        await Assert.ThrowsAsync<ProfileSupportUnavailable>(() => Sync(factory));
        page = new(Epoch, 3, [new(3, personal, "profile", "three", false, At)]);
        await Assert.ThrowsAsync<ProfileSupportUnavailable>(() => Sync(factory));
        Assert.Equal(2, acknowledgements);

        async Task<long> Local(bool hide, long cursor)
        {
            await mod.Client.PutJsonAsync("/api/moderation/profiles/" + personal, new { hidden = hide, reason = "Separate hold" }, HttpStatusCode.OK);
            var item = Assert.Single((await Events(app, cursor)).GetProperty("events").EnumerateArray());
            Assert.True(item.GetProperty("hidden").GetBoolean());
            Assert.False(item.TryGetProperty("sub", out _));
            return item.GetProperty("id").GetInt64();
        }
        var second = await Local(true, first);
        var third = await Local(false, second);
        Assert.True(second > first && third > second);
        page = new(Epoch, 2, [new(2, personal, "profile", "two", false, At)]);
        Assert.False(await Sync(factory));
        var restored = Assert.Single((await Events(other, third)).GetProperty("events").EnumerateArray());
        Assert.False(restored.GetProperty("hidden").GetBoolean());
        Assert.True(restored.GetProperty("id").GetInt64() > third);
        var team = (await user.CreateTeamAsync("Unblocked")).Str("id");
        var agent = (await app.PostJsonAsync($"/v1/workspaces/{team}/agents",
            new { product = "caxadia", actorSub = user.Sub, agentRef = "hero", name = "Hero", role = "viewer" },
            HttpStatusCode.Created)).GetProperty("agent").Str("agentId");
        page = new(Epoch, 4, [new(3, agent, "agent", "v", true, At),
            new(4, Ids.New(Ids.Workspace, DateTimeOffset.UtcNow), "profile", "deleted", true, At)]);
        Assert.False(await Sync(factory));
        var last = restored.GetProperty("id").GetInt64();
        var agentEvent = Assert.Single((await Events(app, last)).GetProperty("events").EnumerateArray());
        Assert.Equal(agent, agentEvent.Str("itemId"));
        Assert.Empty((await Events(other, last)).GetProperty("events").EnumerateArray());
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            Assert.True((await db.CardAsync(agent, CancellationToken.None)).Hidden);
            Assert.False((await db.CardAsync(team, CancellationToken.None)).Hidden);
            Assert.Equal(4, (await db.ProfileRestrictionCursors.SingleAsync()).Acknowledged);
            Assert.Equal(2, await db.ProfileRestrictions.CountAsync());
        });
    }
}
