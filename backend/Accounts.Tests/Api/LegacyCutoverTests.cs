using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Accounts.Application.Administration;
using Accounts.Application.Moderation;
using Accounts.Application.Profiles;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Moderation;
using Accounts.Domain.Profiles;
using Accounts.Infrastructure.Persistence;
using Accounts.Infrastructure.Profiles;
using Accounts.Tests.TestSupport;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

public sealed class LegacyCutoverTests
{
    private const string Origin = "https://app.caxadia.test";

    private static Dictionary<string, string?> Settings(bool freeze = false)
    {
        var settings = ProviderRequests.Settings(new AdministrationGrant
        {
            Subject = "sub-lead", Permissions = ["profiles.read", "profiles.clear"]
        });
        settings["Administration:ManageIdentity"] = "true";
        settings["Administration:ManageAccess"] = "true";
        settings["App:ProductLinks:caxadia:AppUrl"] = Origin;
        settings["BugReports:Email"] = "old@example.test";
        settings["ProfileSupport:Enabled"] = "true";
        settings["ProfileSupport:Origin"] = "https://internal.test";
        settings["ProfileSupport:PublicOrigin"] = "https://support.test";
        settings[freeze ? "ProfileSupport:FreezeLegacy" : "ProfileSupport:RetireLegacy"] = "true";
        foreach (var key in new[] { "OwnerKey", "ReviewerKey", "ServiceKey" })
            settings["ProfileSupport:" + key] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        return settings;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_authenticated_profile_bridge_remains_without_local_writes_or_mail(bool freeze)
    {
        var offline = false;
        var remote = new FakeHttpMessageHandler(request =>
        {
            Assert.Equal("https://internal.test/internal/support/v1/accounts/reports", request.RequestUri!.AbsoluteUri);
            return offline ? new(HttpStatusCode.ServiceUnavailable) : new(HttpStatusCode.OK)
                { Content = JsonContent.Create(new { id = Guid.NewGuid() }) };
        });
        await using var factory = new AccountsApiFactory(Settings(freeze), services =>
            services.AddHttpClient(ProfileSupportClient.Name).ConfigurePrimaryHttpMessageHandler(() => remote));
        var lead = new TestUser(factory, "lead");
        var reporter = new TestUser(factory, "reporter");
        var target = await lead.PersonalIdAsync();
        await reporter.MeAsync();
        var app = factory.ClientFor(TestTokens.Service("caxadia-service"));
        var config = await app.GetJsonAsync("/api/config");
        Assert.False(config.GetProperty("bugReports").GetBoolean());
        Assert.Equal("https://support.test", config.GetProperty("settings").Str("supportOrigin"));
        Assert.DoesNotContain("internal.test", config.GetRawText());
        foreach (var path in new[] { "/api/moderation/cases", "/api/moderation/cases/abc",
            "/api/moderation/profiles/" + target, "/api/decisions", "/api/operator/admissions" })
            Assert.Equal(HttpStatusCode.NotFound, (await lead.Client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await lead.Client.PutAsJsonAsync("/api/moderation/cases/abc", new { })).StatusCode);
        foreach (var path in new[] { "/api/decisions/1/appeal", "/api/bug-reports" })
            Assert.Equal(HttpStatusCode.NotFound, (await lead.Client.PostAsJsonAsync(path, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.GetAsync("/v1/bug-reports")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.PostAsJsonAsync("/v1/bug-reports", new { })).StatusCode);
        var manifest = await new ProviderRequests(factory.CreateClient()).ManifestAsync(lead.Sub);
        Assert.DoesNotContain("\"hide\"", manifest);
        Assert.DoesNotContain("\"restore\"", manifest);
        Assert.Contains("\"clear\"", manifest);
        var item = new { kind = "profile", id = target, version = "1", url = Origin + "/p/1" };
        var body = new { reporter = reporter.Sub, category = "spam", item };
        await app.PostJsonAsync("/v1/reports", body with { item = item with { kind = "post" } }, HttpStatusCode.NotFound);
        Assert.Equal("validation", (await app.PostJsonAsync("/v1/reports", body, HttpStatusCode.BadRequest)).Code());
        var input = new { body.reporter, body.category, item, requestId = Guid.NewGuid() };
        await app.PostJsonAsync("/v1/reports", input with { reporter = lead.Sub }, HttpStatusCode.BadRequest);
        Assert.Empty(remote.Requests);
        await app.PostJsonAsync("/v1/reports", input, HttpStatusCode.Created);
        offline = true;
        await app.PostJsonAsync("/v1/reports", input, HttpStatusCode.ServiceUnavailable);
        Assert.Equal(2, remote.RequestBodies.Count);
        Assert.All(remote.RequestBodies, data =>
            Assert.Equal(input.requestId.ToString(), JsonDocument.Parse(data).RootElement.Str("requestId")));
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var sender = sp.GetRequiredService<IMediator>();
            Assert.Equal(0, await sender.Send(new RemindModeratorsCommand()));
            Assert.Equal(0, await sender.Send(new PruneReportsCommand()));
            await Assert.ThrowsAsync<DomainException>(() => sender.Send(new ListCasesQuery(lead.Sub, false, null, null)));
            Assert.False(await db.ReportCases.AnyAsync());
            Assert.False(await db.Reports.AnyAsync());
            Assert.False(await db.NotificationEmails.AnyAsync());
            Assert.Equal(freeze ? 0 : 1, await db.StaffDecisions.CountAsync(d => d.Resource == "moderation-cutover"));
        });
    }

    [Fact]
    public void Product_receipt_cannot_target_the_identity_queue()
    {
        static string Key() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var receipt = new LegacyReceipt
        {
            Product = "caxadia", Instance = "fiction", Digest = new string('a', 64), SourceRevision = new string('b', 64)
        };
        var policy = new ProfileSupportOptions
        {
            Enabled = true, RetireLegacy = true, InstanceId = "people", Origin = "https://private.example",
            PublicOrigin = "https://support.example", OwnerKey = Key(), ReviewerKey = Key(), ServiceKey = Key(),
            LegacyReceipts = [receipt]
        };
        Assert.True(policy.Valid(null));
        receipt.Instance = policy.InstanceId;
        Assert.False(policy.Valid(null));
    }

    [Theory]
    [InlineData("Operator:Subjects:0", "sub-lead")]
    [InlineData("ProfileSupport:Enabled", "false")]
    [InlineData("ProfileSupport:PublicOrigin", "http://public.test")]
    [InlineData("ProfileSupport:PublicOrigin", "https://internal.test")]
    [InlineData("ProfileSupport:PublicOrigin", "https://support.test/callback")]
    [InlineData("ProfileSupport:FreezeLegacy", "true")]
    [InlineData("Administration:ManageAccess", "false")]
    public async Task Unsafe_or_partial_delegation_cannot_start(string key, string value)
    {
        var settings = Settings();
        settings[key] = value;
        await using var factory = new AccountsApiFactory(settings);
        var error = Record.Exception(() => factory.CreateClient());
        Assert.NotNull(error);
        Assert.Contains(key.StartsWith("ProfileSupport", StringComparison.Ordinal)
            ? "Check ProfileSupport endpoint" : "Remove legacy operator subjects", error.Message);
    }

    [PostgresFact]
    public async Task Retirement_pins_reconciled_sources_preserves_restrictions_and_cannot_silently_roll_back()
    {
        await using var database = TemporaryDatabase.Create();
        AccountsApiFactory Factory(Dictionary<string, string?> settings) =>
            new(settings, postgresConnectionString: database.ConnectionString);
        static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        var sourceSettings = new Dictionary<string, string?> { ["App:ProductLinks:caxadia:AppUrl"] = Origin };
        var revision = "";
        string profile;
        await using (var prior = Factory(sourceSettings))
        {
            var owner = new TestUser(prior, "owner");
            var reporter = new TestUser(prior, "reporter");
            profile = await owner.PersonalIdAsync();
            await reporter.MeAsync();
            await prior.ClientFor(TestTokens.Service("caxadia-service")).PostJsonAsync("/v1/reports", new
            {
                reporter = reporter.Sub, category = "spam",
                item = new { kind = "post", id = "abc", version = "1", author = new { sub = owner.Sub }, url = Origin + "/abc" }
            }, HttpStatusCode.Created);
            await prior.WithScopeAsync(async sp =>
            {
                var db = sp.GetRequiredService<AccountsDbContext>();
                var row = await db.ReportCases.SingleAsync();
                var reporterId = await db.Accounts.Where(a => a.Sub == reporter.Sub).Select(a => a.Id).SingleAsync();
                row.Decide(reporterId, true, "Legacy item decision", DateTime.UtcNow);
                revision = Hash($"{row.Id}|{row.Revision}|true|Closed\n");
                var agent = ReportCase.Create("caxadia", "agent", "archived-agent", profile, DateTime.UtcNow);
                agent.KeepCopy(new ReportedCopy("v1", Origin + "/agent", "Scout", null, null));
                agent.AddReport(reporterId, "caxadia", ReportCategory.Spam, null, DateTime.UtcNow);
                db.ReportCases.Add(agent);
                db.NotificationEmails.Add(NotificationEmail.BugReport("caxadia", reporterId, "{}", DateTime.UtcNow));
                db.ProfileRestrictions.Add(new ProfileRestriction
                {
                    Source = "accounts", ProfileId = profile, Position = 1, FeedId = 50, ChangedAt = DateTime.UtcNow, Hidden = true
                });
                await db.SaveChangesAsync();
            });
        }
        await Blocked(Settings(freeze: true), "Drain legacy report notifications");
        await using var staleReplica = Factory(sourceSettings);
        await staleReplica.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            (await db.NotificationEmails.SingleAsync(e => e.Kind == NotificationKind.BugReport)).Drop("Test fixture", DateTime.UtcNow);
            await db.SaveChangesAsync();
        });
        await using (var freeze = Factory(Settings(freeze: true)))
        {
            var app = freeze.ClientFor(TestTokens.Service("caxadia-service"));
            var events = (await app.GetJsonAsync("/v1/report-decisions")).GetProperty("events");
            Assert.Contains(events.EnumerateArray(), item => item.Str("kind") == "post" && item.GetProperty("hidden").GetBoolean());
        }
        var retire = Settings();
        async Task Blocked(Dictionary<string, string?> candidate, string expected)
        {
            await using var rejected = Factory(candidate);
            var error = Assert.Throws<InvalidOperationException>(() => rejected.CreateClient());
            Assert.Contains(expected, error.Message);
        }
        // Pending agents and closed hidden agents both stay with the identity bridge.
        foreach (var hide in new[] { true, false })
        {
            await Blocked(retire, "profile and agent case");
            await staleReplica.WithScopeAsync(async sp =>
            {
                var db = sp.GetRequiredService<AccountsDbContext>();
                var agent = await db.ReportCases.Include(c => c.Reports).Include(c => c.Decisions)
                    .SingleAsync(c => c.Kind == "agent");
                agent.Decide((await db.Accounts.FirstAsync()).Id, hide, "Resolved independently", DateTime.UtcNow);
                await db.SaveChangesAsync();
            });
        }
        await Blocked(retire, "reconciled import receipt");
        const string prefix = "ProfileSupport:LegacyReceipts:0:";
        retire[prefix + "Product"] = "caxadia";
        retire[prefix + "Instance"] = "fiction";
        retire[prefix + "Digest"] = Hash("reviewed target import");
        retire[prefix + "SourceRevision"] = Hash("mismatched case");
        await Blocked(retire, "frozen Accounts case revisions");
        retire[prefix + "SourceRevision"] = revision;
        for (var restart = 0; restart < 2; restart++)
        {
            await using var active = Factory(retire);
            var app = active.ClientFor(TestTokens.Service("caxadia-service"));
            var result = await app.GetJsonAsync("/v1/report-decisions");
            var events = result.GetProperty("events").EnumerateArray().ToArray();
            Assert.DoesNotContain(events, entry => entry.Str("kind") == "post");
            var agents = events.Where(entry => entry.Str("kind") == "agent").ToArray();
            Assert.Equal(2, agents.Length);
            Assert.False(agents[^1].GetProperty("hidden").GetBoolean());
            var item = Assert.Single(events, entry => entry.Str("kind") == "profile");
            Assert.True(item.GetProperty("hidden").GetBoolean());
            Assert.Equal(profile, item.Str("itemId"));
            Assert.False(item.TryGetProperty("sub", out _));
            await active.WithScopeAsync(async sp =>
            {
                var db = sp.GetRequiredService<AccountsDbContext>();
                Assert.Equal(2, await db.ReportCases.CountAsync());
                Assert.Equal(2, await db.Reports.CountAsync());
                Assert.Equal(3, await db.StaffDecisions.CountAsync(d => d.Resource == "moderation-cutover"));
            });
        }
        await staleReplica.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            db.ReportCases.Add(ReportCase.Create("caxadia", "post", "late", profile, DateTime.UtcNow));
            await Assert.ThrowsAsync<DomainException>(() => db.SaveChangesAsync());
        });
        retire[prefix + "Digest"] = Hash("altered receipt");
        await Blocked(retire, "pinned transfer");
        await Blocked(sourceSettings, "cannot be reactivated");
        await Blocked(Settings(freeze: true), "Cannot unpin");
    }
}
