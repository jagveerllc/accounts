using System.Net;
using System.Text.Json;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

/// <summary>
/// The workspaces of a person in <c>Operator:Unlimited</c>: what they created and still own has no plan's limits, in every
/// product, and nobody else's workspace gets that from them.
/// </summary>
public sealed class WithoutLimitsTests
{
    private static readonly string[] Products = ["arxtic", "ayrport", "biostox", "caxadia", "chaox", "xygnal"];

    private static Dictionary<string, string?> Operator => new()
    {
        ["Operator:Subjects:0"] = "sub-operator",
        ["Operator:Subjects:1"] = "sub-moderator",
        ["Operator:Unlimited:0"] = "sub-operator"
    };

    // Here Ayrport's Free plan can't publish, so that a right to publish can only come from a plan or from the setting.
    private static BillingSetup Create() => BillingSetup.Create(Operator, AccountsApiFactory.NoFreePublishing);

    private static async Task<JsonElement> StateAsync(AccountsApiFactory factory, string workspace, string product) =>
        await factory.ClientFor(TestTokens.Service($"{product}-service")).GetJsonAsync($"/v1/workspaces/{workspace}?product={product}");

    private static async Task<JsonElement> AyrportAsync(AccountsApiFactory factory, string workspace) =>
        (await factory.ClientFor(TestTokens.Service("ayrport-service")).PostJsonAsync("/v1/entitlements/availability",
            new { product = "ayrport", workspaceIds = new[] { workspace } }, HttpStatusCode.OK))[0];

    private static async Task<int> LossesAsync(AccountsApiFactory factory) =>
        (await factory.ClientFor(TestTokens.Service("ayrport-service")).GetJsonAsync("/v1/entitlements/events?after=0"))
        .GetProperty("events").GetArrayLength();

    private static async Task<bool> UsageUnlimitedAsync(TestUser user, string workspace) =>
        (await user.Client.GetJsonAsync($"/api/workspaces/{workspace}/usage")).GetProperty("pool").GetProperty("unlimited").GetBoolean();

    private static Dictionary<string, int> Capped(JsonElement limits) => limits.EnumerateObject()
        .Where(l => l.Value.ValueKind != JsonValueKind.Null).ToDictionary(l => l.Name, l => l.Value.GetInt32());

    /// <summary>Whether the apps are told to leave out their own caps, too.</summary>
    private static bool SaysUsageHasNoEnd(JsonElement plan) =>
        plan.GetProperty("unlimited").EnumerateArray().Any(limit => limit.GetString() == "usage");

    private static async Task DecideAsync(TestUser admin, string workspace, string action, string? profile = null,
        DateTimeOffset? overrideUntil = null) =>
        await admin.Client.PostJsonAsync("/api/operator/grants", new
        {
            requestId = Guid.NewGuid(), action, product = "ayrport", workspaceId = workspace, profile, reason = "Test",
            expiresAt = overrideUntil, @override = overrideUntil != null
        }, HttpStatusCode.OK);

    [Fact]
    public async Task Everything_they_created_has_the_Enterprise_limits_and_usage_without_an_end()
    {
        await using var setup = Create();
        var app = setup.Factory;
        var me = new TestUser(app, "Operator");
        var team = (await me.CreateTeamAsync("Studio")).Str("id");
        foreach (var workspace in new[] { await me.PersonalIdAsync(), team })
        {
            foreach (var product in Products)
            {
                var state = await StateAsync(app, workspace, product);
                state.Str("tier").Should().Be("enterprise", product);
                state.GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null);
                Capped(state.GetProperty("limits")).Should().BeEquivalentTo(product switch
                {
                    "ayrport" => new Dictionary<string, int> { ["upload_bytes_mb"] = 256 },
                    "chaox" => new() { ["concurrent_cloud_runs"] = 16 },
                    "xygnal" => new() { ["source_interval_hours"] = 1 },
                    _ => []
                }, product);
                SaysUsageHasNoEnd(state).Should().BeTrue(product);
            }
            var serving = await AyrportAsync(app, workspace);
            serving.GetProperty("canServe").GetBoolean().Should().BeTrue();
            serving.GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null);
            serving.GetProperty("limits").GetProperty("monthly_delivery_mb").ValueKind.Should().Be(JsonValueKind.Null);
            (await UsageUnlimitedAsync(me, workspace)).Should().BeTrue();
        }
        var claim = await app.ClientFor(TestTokens.Service("arxtic-service"))
            .GetJsonAsync($"/v1/accounts/{me.Sub}/workspaces?product=arxtic");
        claim.GetProperty("workspaces").EnumerateArray()
            .Select(w => w.GetProperty("products").GetProperty("arxtic")).Should().HaveCount(2).And.OnlyContain(plan =>
                plan.Str("tier") == "enterprise" && SaysUsageHasNoEnd(plan));

        // Far more than any plan includes, a period later too.
        var chaox = app.ClientFor(TestTokens.Service("chaox-service"));
        for (var i = 0; i < 2; i++)
        {
            (await chaox.UseAsync(new
            {
                workspaceId = team, product = "chaox", accountSub = me.Sub, meter = "cloud_cpu_seconds",
                quantity = 1_000_000_000, idempotencyKey = $"run-{i}"
            })).ValueKind.Should().Be(JsonValueKind.Object);
            app.Time.Advance(TimeSpan.FromDays(40));
        }
        await new TestUser(app, "Operator").CreateTeamAsync("After usage");
    }

    [Fact]
    public async Task Their_Teams_take_any_number_of_people_and_they_may_make_many()
    {
        await using var setup = Create();
        var me = new TestUser(setup.Factory, "Operator");
        var team = (await me.CreateTeamAsync("Studio")).Str("id");
        for (var i = 0; i < 12; i++)
            await me.AddMemberAsync(team, new TestUser(setup.Factory, $"Member{i}"));
        for (var i = 0; i < 12; i++)
            await me.CreateTeamAsync($"Team {i}");
    }

    [Fact]
    public async Task Other_peoples_workspaces_keep_their_plan_even_when_the_operator_becomes_Owner()
    {
        await using var setup = Create();
        var app = setup.Factory;
        var me = new TestUser(app, "Operator");
        var customer = new TestUser(app, "Customer");
        var moderator = new TestUser(app, "Moderator");
        var team = (await customer.CreateTeamAsync("Customers")).Str("id");
        app.Time.Advance(TimeSpan.FromMinutes(1)); // Only who joined when the Team was made is who made it.
        await customer.AddMemberAsync(team, me);
        await customer.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{await me.AccountIdAsync()}", new { role = "owner" },
            HttpStatusCode.OK);

        foreach (var (user, workspace) in new[]
                 {
                     (customer, team), (customer, await customer.PersonalIdAsync()),
                     // An operator who isn't on the list, such as someone who only moderates.
                     (moderator, await moderator.PersonalIdAsync())
                 })
        {
            var state = await StateAsync(app, workspace, "chaox");
            state.Str("tier").Should().Be("free");
            SaysUsageHasNoEnd(state).Should().BeFalse();
            (await AyrportAsync(app, workspace)).GetProperty("canServe").GetBoolean().Should().BeFalse();
            (await UsageUnlimitedAsync(user, workspace)).Should().BeFalse();
        }
    }

    [Fact]
    public async Task A_Team_has_its_plans_limits_again_when_its_creator_no_longer_owns_it()
    {
        await using var setup = Create();
        var app = setup.Factory;
        var me = new TestUser(app, "Operator");
        var next = new TestUser(app, "Next");
        var team = (await me.CreateTeamAsync("Studio")).Str("id");
        await me.AddMemberAsync(team, next);
        await me.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{await next.AccountIdAsync()}", new { role = "owner" },
            HttpStatusCode.OK);
        (await StateAsync(app, team, "arxtic")).Str("tier").Should().Be("enterprise");
        await app.ProcessClaimSyncAsync();
        Task<long> RevisionAsync() => app.WithScopeAsync(sp =>
            sp.GetRequiredService<AccountsDbContext>().Workspaces.Where(w => w.Id == team).Select(w => w.ClaimRevision).SingleAsync());
        var revision = await RevisionAsync();

        await next.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{await me.AccountIdAsync()}", new { role = "admin" },
            HttpStatusCode.OK);

        (await StateAsync(app, team, "arxtic")).Str("tier").Should().Be("free");
        (await UsageUnlimitedAsync(next, team)).Should().BeFalse();
        (await RevisionAsync()).Should().BeGreaterThan(revision, "everyone's token has the old limits");
        await app.WithScopeAsync(async sp =>
        {
            var id = await next.AccountIdAsync();
            (await sp.GetRequiredService<AccountsDbContext>().ClaimSyncRequests.AnyAsync(r => r.AccountId == id)).Should().BeTrue();
        });
    }

    [Fact]
    public async Task A_plan_that_ends_takes_nothing_offline()
    {
        await using var setup = Create();
        var app = setup.Factory;
        var me = new TestUser(app, "Operator");
        var workspace = await me.PersonalIdAsync();
        var subscription = await setup.SubscribeAsync(me, workspace, "ayrport", "pro");
        (await StateAsync(app, workspace, "ayrport")).Str("tier").Should().Be("enterprise", "a plan gives no less");
        await me.Client.PostJsonAsync($"/api/workspaces/{workspace}/billing/cancel", null, HttpStatusCode.OK);
        (await StateAsync(app, workspace, "ayrport")).GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null);

        app.Time.Advance(new DateTimeOffset(subscription.PeriodEnd, TimeSpan.Zero) - app.Time.GetUtcNow() + TimeSpan.FromMinutes(1));
        (await LossesAsync(app)).Should().Be(0);
        (await AyrportAsync(app, workspace)).GetProperty("canServe").GetBoolean().Should().BeTrue();
        await setup.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(subscription));
        (await LossesAsync(app)).Should().Be(0);
        (await StateAsync(app, workspace, "ayrport")).Str("tier").Should().Be("enterprise");
    }

    [Fact]
    public async Task What_an_operator_decided_for_the_workspace_comes_first()
    {
        await using var setup = Create();
        var app = setup.Factory;
        var me = new TestUser(app, "Operator");
        var workspace = await me.PersonalIdAsync();
        async Task<bool> ServesAsync() => (await AyrportAsync(app, workspace)).GetProperty("canServe").GetBoolean();
        async Task<string> TierAsync() => (await StateAsync(app, workspace, "ayrport")).Str("tier");

        // To see a smaller plan as its customers do, for an hour.
        await DecideAsync(me, workspace, "grant", "free", app.Time.GetUtcNow().AddHours(1));
        (await TierAsync()).Should().Be("free");
        SaysUsageHasNoEnd(await StateAsync(app, workspace, "ayrport")).Should().BeFalse();
        (await ServesAsync()).Should().BeFalse();
        (await LossesAsync(app)).Should().Be(1);
        app.Time.Advance(TimeSpan.FromHours(1));
        (await TierAsync()).Should().Be("enterprise");
        (await ServesAsync()).Should().BeTrue();
        me = new TestUser(app, "Operator"); // Decisions need a recent sign-in.

        // A grant that only adds, and its end, change nothing.
        await DecideAsync(me, workspace, "grant", "pro");
        (await TierAsync()).Should().Be("enterprise");
        await DecideAsync(me, workspace, "revoke");
        (await TierAsync()).Should().Be("enterprise");
        (await ServesAsync()).Should().BeTrue();
        (await LossesAsync(app)).Should().Be(1);

        await DecideAsync(me, workspace, "suspend");
        (await ServesAsync()).Should().BeFalse();
        (await LossesAsync(app)).Should().Be(2);
        (await StateAsync(app, workspace, "chaox")).Str("tier").Should().Be("enterprise", "only Ayrport is suspended");
    }
}
