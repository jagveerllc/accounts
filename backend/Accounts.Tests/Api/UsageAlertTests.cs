using System.Net;
using Accounts.Application.Email;
using Accounts.Application.Usage;
using Accounts.Domain.Usage;
using Accounts.Infrastructure.Email;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

/// <summary>
/// Usage alerts: Owners and Admins get an email when a workspace passes 50 %, 80 % and 100 % of its included usage or of
/// its on-demand spend limit, once per period each, as their notification preferences say (80 % and 100 % by default).
/// With the example catalog a Free Personal workspace includes 1.00 USD; <c>chaox.cloud_cpu_seconds</c> costs 0.00005
/// USD a second, so 10,000 seconds is 50 % and 16,000 seconds 80 %.
/// </summary>
public class UsageAlertTests
{
    private static object Usage(string workspace, string sub, decimal seconds, string key) => new
    {
        workspaceId = workspace, product = "chaox", accountSub = sub, meter = "cloud_cpu_seconds", quantity = seconds,
        idempotencyKey = key
    };

    private static Task<int> SendAsync(AccountsApiFactory factory) =>
        factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new SendUsageAlertsCommand()));

    private static Task<List<UsageAlert>> AlertsAsync(AccountsApiFactory factory) =>
        factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().UsageAlerts.AsNoTracking().OrderBy(a => a.Id).ToListAsync());

    [Theory]
    [InlineData(0, 49, 100, new int[0])]
    [InlineData(0, 79, 100, new[] { 50 })]
    [InlineData(50, 80, 100, new[] { 80 })]
    [InlineData(0, 80, 100, new[] { 50, 80 })]
    [InlineData(79, 100, 100, new[] { 80, 100 })]
    [InlineData(80, 99, 100, new int[0])]
    [InlineData(99, 150, 100, new[] { 100 })]
    [InlineData(100, 150, 100, new int[0])]
    [InlineData(0, 50, 0, new int[0])]
    [InlineData(0, 3, 3, new[] { 50, 80, 100 })]
    public void Passed_IsEachThresholdCrossedByTheCharge(long before, long after, long limit, int[] expected) =>
        UsageAlert.Passed(before, after, limit).Should().Equal(expected);

    [Theory]
    [InlineData(new[] { 80, 100 }, 0, 50, false)]
    [InlineData(new[] { 80, 100 }, 50, 80, true)]
    [InlineData(new[] { 80, 100 }, 0, 80, true)]
    [InlineData(new[] { 50 }, 0, 80, true)]
    [InlineData(new[] { 50 }, 50, 80, false)]
    [InlineData(new[] { 50 }, 0, 100, true)]
    [InlineData(new[] { 100 }, 0, 80, false)]
    [InlineData(new int[0], 0, 100, false)]
    public void Covers_EveryThresholdSinceThePreviousAlert(int[] wanted, int previous, int threshold, bool expected) =>
        UsageAlert.Covers(wanted, previous, threshold).Should().Be(expected);

    [Fact]
    public async Task IncludedUsage_AlertsAt80And100Percent_OncePerPeriod()
    {
        var sender = new RecordingEmailSender();
        await using var factory = new AccountsApiFactory(configureServices: AccountsApiFactory.OneDollarFree + (s => s.AddSingleton<IEmailSender>(sender)));
        var ada = new TestUser(factory, "Ada", email: "ada@example.com");
        var personal = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));

        await chaox.UseAsync(Usage(personal, ada.Sub, 15_999, "a"));
        var half = (await AlertsAsync(factory)).Should().ContainSingle().Subject;
        half.Threshold.Should().Be(50, "50 % is recorded for whoever wants it");
        (await SendAsync(factory)).Should().Be(1);
        sender.Alerts.Should().BeEmpty("by default people get 80 % and 100 % only");
        (await AlertsAsync(factory)).Single().LastError.Should().Be("not-wanted");

        // A reservation committed past 80 %.
        var held = await chaox.PostJsonAsync("/v1/usage/reservations", Usage(personal, ada.Sub, 1, "b"), HttpStatusCode.Created);
        await chaox.PostJsonAsync($"/v1/usage/reservations/{held.Str("reservationId")}/commit", new { quantity = 1 }, HttpStatusCode.OK);
        await chaox.UseAsync(Usage(personal, ada.Sub, 100, "c"));
        (await SendAsync(factory)).Should().Be(1);
        (await SendAsync(factory)).Should().Be(0, "each alert is sent once");

        var first = sender.Alerts.Should().ContainSingle().Subject;
        first.To.Should().Be("ada@example.com");
        first.WorkspaceName.Should().BeNull("a Personal workspace");
        first.Kind.Should().Be(UsageAlertKind.IncludedUsage);
        first.Threshold.Should().Be(80);
        first.UsedUsd.Should().Be("0.800000");
        first.LimitUsd.Should().Be("1.000000");
        first.Url.Should().Be($"http://localhost:8300/w/{personal}/usage");
        UsageAlertMessage.Subject(first).Should().Be("Your Personal workspace has used 80% of its included usage");
        UsageAlertMessage.Body(first).Should().Contain("has used $0.80 of the $1.00 of usage included in its plan");

        // Past 100 %, the usage still lands; one more alert, and nothing more this period.
        var running = await chaox.PostJsonAsync("/v1/usage/reservations", Usage(personal, ada.Sub, 1, "e"), HttpStatusCode.Created);
        await chaox.UseAsync(Usage(personal, ada.Sub, 10_000, "d"));
        await chaox.PostJsonAsync($"/v1/usage/reservations/{running.Str("reservationId")}/commit", new { quantity = 10_000 }, HttpStatusCode.OK);
        (await SendAsync(factory)).Should().Be(1);
        sender.Alerts.Select(a => a.Threshold).Should().Equal(80, 100);
        UsageAlertMessage.Subject(sender.Alerts[1]).Should().Be("Your Personal workspace has used all of its included usage");
        sender.Alerts.Should().OnlyContain(a => a.PreferencesUrl == "http://localhost:8300/email");
        UsageAlertMessage.Body(sender.Alerts[1]).Should().Contain("Choose which usage alerts you get on your account page:");
        var alerts = await AlertsAsync(factory);
        alerts.Select(a => a.Threshold).Should().Equal(50, 80, 100);
        alerts.Skip(1).Should().OnlyContain(a => a.SentAt != null && a.Recipients == 1);

        // The next period starts over: a jump past every threshold records (and sends) only the highest.
        var next = alerts[0].PeriodEnd;
        factory.Time.SetUtcNow(next.AddMinutes(1));
        await chaox.UseAsync(Usage(personal, ada.Sub, 20_000, "f"));
        (await SendAsync(factory)).Should().Be(1);
        sender.Alerts.Select(a => a.Threshold).Should().Equal(80, 100, 100);
        (await AlertsAsync(factory))[3].PeriodStart.Should().Be(next);
    }

    [Fact]
    public async Task TeamAlerts_GoToOwnersAndAdminsWithVerifiedEmail()
    {
        var sender = new RecordingEmailSender();
        await using var factory = new AccountsApiFactory(configureServices: s => s.AddSingleton<IEmailSender>(sender));
        var owner = new TestUser(factory, "Owner");
        var admin = new TestUser(factory, "Admin");
        var member = new TestUser(factory, "Member");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, admin, "admin");
        await owner.AddMemberAsync(team, member, "member");
        // Free teams include no usage and have no spend limit, so usage paid from credit passes nothing.
        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/dev/credit", new { amountUsd = 5 }, HttpStatusCode.OK);
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));
        await chaox.UseAsync(Usage(team, member.Sub, 20_000, "t"));
        (await AlertsAsync(factory)).Should().BeEmpty("a team without included usage or a spend limit has nothing to pass");

        // Seed an alert for the team directly, as a charge would, and check who gets it.
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var now = factory.Time.GetUtcNow().UtcDateTime;
            db.UsageAlerts.Add(UsageAlert.Create(team, now.AddDays(-1), now.AddDays(20), UsageAlertKind.IncludedUsage, 100,
                10_000_000, 10_000_000, now));
            await db.SaveChangesAsync();
        });
        sender.Failing.Add(admin.Email);
        (await SendAsync(factory)).Should().Be(1);

        sender.Alerts.Should().ContainSingle().Which.To.Should().Be(owner.Email, "Members don't get it, and the Admin's send failed");
        sender.Alerts[0].WorkspaceName.Should().Be("Acme");
        UsageAlertMessage.Body(sender.Alerts[0]).Should().StartWith("The team \"Acme\" has used $10.00 of the $10.00");
        var alert = (await AlertsAsync(factory)).Single();
        alert.SentAt.Should().NotBeNull("one recipient got it, so it isn't sent again");
        alert.Recipients.Should().Be(1);
    }

    [Fact]
    public async Task FailedSends_AreRetriedWithBackoff_AndStaleAlertsAreDropped()
    {
        var sender = new RecordingEmailSender();
        await using var factory = new AccountsApiFactory(configureServices: AccountsApiFactory.OneDollarFree + (s => s.AddSingleton<IEmailSender>(sender)));
        var ada = new TestUser(factory, "Ada", email: "ada@example.com");
        var unverified = new TestUser(factory, "Bob", email: "bob@example.com", emailVerified: false);
        var personal = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var bobs = (await unverified.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));
        sender.Failing.Add("ada@example.com");

        await chaox.UseAsync(Usage(personal, ada.Sub, 16_000, "a"));
        await chaox.UseAsync(Usage(bobs, unverified.Sub, 16_000, "b"));
        (await SendAsync(factory)).Should().Be(2);
        (await SendAsync(factory)).Should().Be(0, "the failed one waits for its backoff");
        var alerts = await AlertsAsync(factory);
        alerts.Single(a => a.WorkspaceId == bobs).LastError.Should().Be("no-recipients", "unverified addresses get nothing");
        alerts.Single(a => a.WorkspaceId == personal).Attempts.Should().Be(1);

        factory.Time.Advance(TimeSpan.FromMinutes(1));
        sender.Failing.Clear();
        (await SendAsync(factory)).Should().Be(1);
        sender.Alerts.Should().ContainSingle().Which.To.Should().Be("ada@example.com");

        // An alert nobody could send for two days is dropped rather than sent late.
        await chaox.UseAsync(Usage(personal, ada.Sub, 4_000, "c"));
        sender.Failing.Add("ada@example.com");
        (await SendAsync(factory)).Should().Be(1);
        factory.Time.Advance(UsageAlert.SendWindow + TimeSpan.FromMinutes(1));
        sender.Failing.Clear();
        (await SendAsync(factory)).Should().Be(1);
        sender.Alerts.Should().ContainSingle();
        var dropped = (await AlertsAsync(factory)).Single(a => a.Threshold == 100);
        dropped.DroppedAt.Should().NotBeNull();
        dropped.LastError.Should().Be("stale");
    }

    [Fact]
    public async Task SpendLimit_AlertsAt80And100Percent()
    {
        var sender = new RecordingEmailSender();
        await using var s = BillingSetup.Create(services: services => services.AddSingleton<IEmailSender>(sender));
        var ada = new TestUser(s.Factory, "Ada");
        var personal = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var chaox = s.Factory.ClientFor(TestTokens.Service("chaox-service"));
        await s.SubscribeAsync(ada, personal, "chaox", "pro");
        (await ada.Client.PutAsync($"/api/workspaces/{personal}/billing/on-demand",
            System.Net.Http.Json.JsonContent.Create(new { enabled = true, spendLimitUsd = 2 }))).EnsureSuccessStatusCode();

        // 15 USD included (Pro 10 + Free Personal 5), then 1.60 USD on demand: 80 % of the 2 USD limit.
        await chaox.UseAsync(Usage(personal, ada.Sub, 300_000, "included"));
        await chaox.UseAsync(Usage(personal, ada.Sub, 32_000, "od1"));
        await chaox.UseAsync(Usage(personal, ada.Sub, 10_000, "od2"));
        (await SendAsync(s.Factory)).Should().Be(3);

        sender.Alerts.Select(a => (a.Kind, a.Threshold)).Should().Equal(
            (UsageAlertKind.IncludedUsage, 100), (UsageAlertKind.SpendLimit, 80), (UsageAlertKind.SpendLimit, 100));
        var limit = sender.Alerts[2];
        limit.LimitUsd.Should().Be("2.000000");
        limit.UsedUsd.Should().Be("2.000000", "billing stops at the limit");
        limit.Url.Should().EndWith($"/w/{personal}/billing");
        UsageAlertMessage.Subject(limit).Should().Be("Your Personal workspace has reached its on-demand spend limit");
    }

    private static object Preferences(int[] includedUsage, int[] spendLimit) =>
        new { activity = true, digest = "off", usageAlerts = new { includedUsage, spendLimit } };

    [Fact]
    public async Task Preferences_DefaultTo80And100_AndAreChecked()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada");

        var defaults = await ada.Client.GetJsonAsync("/api/account/notifications");
        var alerts = defaults.GetProperty("usageAlerts");
        alerts.GetProperty("includedUsage").EnumerateArray().Select(t => t.GetInt32()).Should().Equal(80, 100);
        alerts.GetProperty("spendLimit").EnumerateArray().Select(t => t.GetInt32()).Should().Equal(80, 100);
        alerts.GetProperty("thresholds").EnumerateArray().Select(t => t.GetInt32()).Should().Equal(50, 80, 100);

        var saved = await ada.Client.PutJsonAsync("/api/account/notifications", Preferences([100, 50, 50], []), HttpStatusCode.OK);
        saved.GetProperty("usageAlerts").GetProperty("includedUsage").EnumerateArray().Select(t => t.GetInt32())
            .Should().Equal([50, 100], "sorted, without repeats");
        saved.GetProperty("usageAlerts").GetProperty("spendLimit").GetArrayLength().Should().Be(0);
        (await ada.Client.GetJsonAsync("/api/account/notifications")).GetProperty("usageAlerts").GetProperty("includedUsage")
            .GetArrayLength().Should().Be(2);

        (await ada.Client.PutJsonAsync("/api/account/notifications", Preferences([60], []), HttpStatusCode.BadRequest))
            .Code().Should().Be("invalid-threshold");
        await ada.Client.PutJsonAsync("/api/account/notifications", new { activity = true, digest = "off", usageAlerts = new { includedUsage = new[] { 80 } } },
            HttpStatusCode.BadRequest);
        await ada.Client.PutJsonAsync("/api/account/notifications", new { }, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Preferences_ChooseThresholds_AndAJumpCountsForTheThresholdsItPassed()
    {
        var sender = new RecordingEmailSender();
        await using var factory = new AccountsApiFactory(configureServices: AccountsApiFactory.OneDollarFree + (s => s.AddSingleton<IEmailSender>(sender)));
        var ada = new TestUser(factory, "Ada", email: "ada@example.com");
        var personal = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));
        await ada.Client.PutJsonAsync("/api/account/notifications", Preferences([50], []), HttpStatusCode.OK);

        // 50 % on its own: sent. 80 % and 100 % aren't wanted.
        await chaox.UseAsync(Usage(personal, ada.Sub, 10_000, "a"));
        await chaox.UseAsync(Usage(personal, ada.Sub, 6_000, "b"));
        await chaox.UseAsync(Usage(personal, ada.Sub, 4_000, "c"));
        (await SendAsync(factory)).Should().Be(3);
        sender.Alerts.Should().ContainSingle().Which.Threshold.Should().Be(50);
        (await AlertsAsync(factory)).Select(a => a.LastError).Should().Equal(null, "not-wanted", "not-wanted");

        // Next period, usage jumps from nothing to 85 %: only 80 % is recorded, and it stands for 50 % too.
        factory.Time.SetUtcNow((await AlertsAsync(factory))[0].PeriodEnd.AddMinutes(1));
        await chaox.UseAsync(Usage(personal, ada.Sub, 17_000, "d"));
        (await SendAsync(factory)).Should().Be(1);
        sender.Alerts.Select(a => a.Threshold).Should().Equal(50, 80);

        // Nothing at all.
        await ada.Client.PutJsonAsync("/api/account/notifications", Preferences([], []), HttpStatusCode.OK);
        await chaox.UseAsync(Usage(personal, ada.Sub, 4_000, "e"));
        (await SendAsync(factory)).Should().Be(1);
        sender.Alerts.Should().HaveCount(2);
    }

    [Fact]
    public async Task TeamAlerts_FollowEachManagersPreferences()
    {
        var sender = new RecordingEmailSender();
        await using var factory = new AccountsApiFactory(configureServices: s => s.AddSingleton<IEmailSender>(sender));
        var owner = new TestUser(factory, "Owner");
        var admin = new TestUser(factory, "Admin");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, admin, "admin");
        await owner.Client.PutJsonAsync("/api/account/notifications", Preferences([], [50, 80, 100]), HttpStatusCode.OK);

        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var now = factory.Time.GetUtcNow().UtcDateTime;
            db.UsageAlerts.Add(UsageAlert.Create(team, now.AddDays(-1), now.AddDays(20), UsageAlertKind.IncludedUsage, 80,
                8_000_000, 10_000_000, now));
            db.UsageAlerts.Add(UsageAlert.Create(team, now.AddDays(-1), now.AddDays(20), UsageAlertKind.SpendLimit, 50,
                5_000_000, 10_000_000, now));
            await db.SaveChangesAsync();
        });
        (await SendAsync(factory)).Should().Be(2);

        sender.Alerts.Select(a => (a.To, a.Kind)).Should().BeEquivalentTo(new[]
        {
            (admin.Email, UsageAlertKind.IncludedUsage),
            (owner.Email, UsageAlertKind.SpendLimit)
        });
        (await AlertsAsync(factory)).Should().OnlyContain(a => a.Recipients == 1);
    }
}
