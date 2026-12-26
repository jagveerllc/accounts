using System.Net;
using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Domain.Billing;
using Accounts.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using FluentAssertions;

namespace Accounts.Tests.Api;

public sealed class OperatorAccessTests
{
    private static AccountsApiFactory Create(string admission = "open") =>
        new(new Dictionary<string, string?>
        {
            ["Instance:Admission"] = admission,
            ["Operator:Subjects:0"] = "sub-operator"
        }, AccountsApiFactory.NoFreePublishing);

    [Theory]
    [InlineData("invite", "admission-required")]
    [InlineData("approval", "admission-pending")]
    [InlineData("closed", "admission-closed")]
    public async Task Registration_is_independent_from_workspace_roles(string mode, string code)
    {
        await using var factory = Create(mode);
        var person = new TestUser(factory, "Person");
        var admin = new TestUser(factory, "Operator");
        var denied = await person.Client.GetJsonAsync("/api/me", HttpStatusCode.Forbidden);
        denied.Str("code").Should().Be(code);
        (await admin.MeAsync()).GetProperty("operator").GetBoolean().Should().BeTrue();
        var pending = await admin.Client.GetJsonAsync("/api/operator/admissions");
        pending.GetProperty("items").GetArrayLength().Should().Be(mode == "approval" ? 1 : 0);
        var request = new { requestId = Guid.NewGuid(), subject = person.Sub, action = "allow", reason = "Known user" };
        await admin.Client.PostJsonAsync("/api/operator/admissions", request, HttpStatusCode.OK);
        await admin.Client.PostJsonAsync("/api/operator/admissions", request, HttpStatusCode.OK);
        if (mode == "closed")
        {
            await person.Client.GetJsonAsync("/api/me", HttpStatusCode.Forbidden);
            return;
        }
        (await person.MeAsync()).GetProperty("workspaces").GetArrayLength().Should().Be(1);
        (await person.MeAsync()).TryGetProperty("operator", out _).Should().BeFalse();
        // Every app of this catalog is open, so nobody needs the App access page.
        (await admin.MeAsync()).TryGetProperty("appAccess", out _).Should().BeFalse();
        await person.Client.GetJsonAsync("/api/operator/admissions", HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Only_effective_manual_grants_report_a_deadline_in_claims_and_live_workspace_views()
    {
        await using var factory = Create();
        var admin = new TestUser(factory, "Operator");
        var owner = new TestUser(factory, "Editor");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var end = factory.Time.GetUtcNow().AddHours(1);
        await admin.Client.PostJsonAsync("/api/operator/grants", new
        {
            requestId = Guid.NewGuid(), action = "grant", product = "caxadia",
            workspaceId = workspace, profile = "pro", expiresAt = end, reason = "Trial"
        }, HttpStatusCode.OK);
        using var service = factory.ClientFor(TestTokens.Service("caxadia-service"));
        var stateUrl = $"/v1/workspaces/{workspace}?product=caxadia";
        var claimUrl = $"/v1/accounts/{owner.Sub}/workspaces?product=caxadia";
        var state = await service.GetJsonAsync(stateUrl);
        state.Str("tier").Should().Be("pro");
        state.GetProperty("validUntil").GetDateTimeOffset().Should().Be(end);
        var current = (await service.GetJsonAsync(claimUrl)).GetProperty("workspaces")[0];
        current.GetProperty("validUntil").GetDateTimeOffset().Should().Be(end);
        factory.Time.Advance(TimeSpan.FromHours(1));
        var expired = await service.GetJsonAsync(stateUrl);
        expired.Str("tier").Should().Be("free");
        expired.GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null);
        var after = (await service.GetJsonAsync(claimUrl)).GetProperty("workspaces")[0];
        after.GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Theory]
    [InlineData("approval", "InvitedSubjects")]
    [InlineData("invite", "ApprovedSubjects")]
    public async Task Static_subject_lists_do_not_carry_over_between_admission_policies(string mode, string other)
    {
        await using var app = new AccountsApiFactory(new Dictionary<string, string?>
        {
            ["Instance:Admission"] = mode,
            ["Operator:Subjects:0"] = "sub-operator",
            [$"Instance:{other}:0"] = "sub-person"
        });
        await new TestUser(app, "Person").Client.GetJsonAsync("/api/me", HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_paid_product_wins_unless_overridden_and_recovers_when_the_override_expires()
    {
        await using var setup = BillingSetup.Create(new() { ["Operator:Subjects:0"] = "sub-operator" },
            services: AccountsApiFactory.NoFreePublishing);
        var app = setup.Factory;
        var owner = new TestUser(app, "Owner");
        var admin = new TestUser(app, "Operator");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        using var reader = Reader(app);
        var end = app.Time.GetUtcNow().AddHours(1);
        var grant = new
        {
            requestId = Guid.NewGuid(), action = "grant", product = "ayrport",
            workspaceId = workspace, profile = "free", expiresAt = end, reason = "Limit features", @override = false
        };
        await admin.Client.PostJsonAsync("/api/operator/grants", grant, HttpStatusCode.OK);
        (await Status(reader, workspace)).Str("grantSource").Should().Be("subscription");
        var limited = grant with { requestId = Guid.NewGuid(), @override = true };
        await admin.Client.PostJsonAsync("/api/operator/grants", limited, HttpStatusCode.OK);
        (await Status(reader, workspace)).GetProperty("canServe").GetBoolean().Should().BeFalse();
        app.Time.Advance(TimeSpan.FromHours(1));
        var restored = await Status(reader, workspace);
        restored.Str("grantSource").Should().Be("subscription");
        restored.GetProperty("canServe").GetBoolean().Should().BeTrue();
        (await reader.GetJsonAsync("/v1/entitlements/events")).GetProperty("events")
            .GetArrayLength().Should().Be(1);
    }

    [Theory]
    [InlineData(false, false, "reader_v1")]
    [InlineData(true, false, "reader_v1")]
    [InlineData(false, true, "reader_v1")]
    [InlineData(true, true, "reader_v1")]
    [InlineData(true, false, "arxtic_pro_monthly")]
    public async Task Paid_coverage_displaces_only_an_effective_non_override_for_the_same_product(
        bool wasPaid, bool preferManual, string nextItem)
    {
        await using var setup = BillingSetup.Create(new() { ["Operator:Subjects:0"] = "sub-operator" },
            extension: catalog =>
            {
                AccountsApiFactory.WithoutFreePublishing(catalog);
                catalog.Billing!.Items["reader_v1"] = new()
                {
                    Product = "reader", Tier = "reader", Name = "Reader", Version = 1,
                    WorkspaceKind = "personal", PerSeat = false, UnitAmountUsd = 5, Interval = "monthly",
                    Profiles = new() { ["ayrport"] = "free" }
                };
            });
        var app = setup.Factory;
        var admin = new TestUser(app, "Operator");
        var workspace = (await admin.MeAsync()).GetProperty("workspaces")[0].Str("id");
        using var reader = Reader(app);
        var start = app.Time.GetUtcNow().UtcDateTime;
        var end = start.AddMonths(1);
        Task Bill(string item) => app.WithScopeAsync(async services =>
        {
            var db = services.GetRequiredService<IAccountsDbContext>();
            await db.WithLockedBillingAsync(workspace, async billing =>
            {
                billing.ApplySubscription(new SubscriptionState("sub_fixture", "cus_fixture",
                    SubscriptionStatus.Active, BillingInterval.Monthly, [new PlanItem(item, 1)], null,
                    start, end, false), app.Time.GetUtcNow().UtcDateTime, TimeSpan.Zero);
                billing.MarkPaidThrough(end);
                return await db.SaveChangesAsync();
            }, default);
        });

        if (wasPaid) await Bill("ayrport_pro_monthly");
        var expires = app.Time.GetUtcNow().AddHours(2);
        await admin.Client.PostJsonAsync("/api/operator/grants", new
        {
            requestId = Guid.NewGuid(), action = "grant", product = "ayrport",
            workspaceId = workspace, profile = "pro", reason = "Temporary publishing",
            expiresAt = expires, @override = preferManual
        }, HttpStatusCode.OK);
        (await Status(reader, workspace)).GetProperty("canServe").GetBoolean().Should().BeTrue();

        app.Time.Advance(TimeSpan.FromMinutes(10));
        var changed = app.Time.GetUtcNow();
        await Bill(nextItem);
        await Bill(nextItem);
        var displaced = !preferManual && nextItem == "reader_v1";
        (await Status(reader, workspace)).GetProperty("canServe").GetBoolean().Should().Be(!displaced);
        (await reader.GetJsonAsync("/v1/entitlements/events")).GetProperty("events")
            .GetArrayLength().Should().Be(displaced ? 1 : 0);

        // A shadowed grant expiring must not emit a duplicate. An effective one loses access at expiry.
        app.Time.Advance(TimeSpan.FromHours(3));
        var events = (await reader.GetJsonAsync("/v1/entitlements/events")).GetProperty("events");
        events.GetArrayLength().Should().Be(1);
        events[0].GetProperty("effectiveAt").GetDateTimeOffset().Should().Be(displaced ? changed : expires);
    }

    [Fact]
    public async Task Suspension_is_distinct_from_explicit_workspace_deletion_and_unknown_ids()
    {
        await using var app = Create();
        var owner = new TestUser(app, "Owner");
        var admin = new TestUser(app, "Operator");
        var team = (await owner.CreateTeamAsync("Writers")).Str("id");
        using var reader = Reader(app);
        await admin.Client.PostJsonAsync("/api/operator/grants", new
        {
            requestId = Guid.NewGuid(), action = "suspend", product = "ayrport",
            workspaceId = team, reason = "Review"
        }, HttpStatusCode.OK);
        (await Status(reader, team)).Str("workspaceState").Should().Be("suspended");
        await owner.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);
        (await Status(reader, team)).Str("workspaceState").Should().Be("deleted");
        (await Status(reader, "unknown")).Str("workspaceState").Should().Be("unknown");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Grant_and_revoke_never_release_a_suspension(bool paid)
    {
        await using var setup = BillingSetup.Create(new() { ["Operator:Subjects:0"] = "sub-operator" });
        var app = setup.Factory;
        var owner = new TestUser(app, "Owner");
        var admin = new TestUser(app, "Operator");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        if (paid) await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        using var reader = Reader(app);
        Task<JsonElement> Change(string action) => admin.Client.PostJsonAsync("/api/operator/grants", new
        {
            requestId = Guid.NewGuid(), action, product = "ayrport", workspaceId = workspace,
            profile = action == "grant" ? "pro" : null, reason = "Review"
        }, HttpStatusCode.OK);
        await Change("grant");
        await Change("suspend");
        (await Status(reader, workspace)).Str("workspaceState").Should().Be("suspended");
        await Change("revoke");
        (await Status(reader, workspace)).GetProperty("canServe").GetBoolean().Should().BeFalse();
        await Change("grant");
        (await Status(reader, workspace)).Str("workspaceState").Should().Be("suspended");
        await Change("resume");
        (await Status(reader, workspace)).Str("grantSource").Should().Be(paid ? "subscription" : "manual");
        (await reader.GetJsonAsync("/v1/entitlements/events")).GetProperty("events")
            .GetArrayLength().Should().Be(1);
    }

    private static HttpClient Reader(AccountsApiFactory factory) =>
        factory.ClientFor(TestTokens.Service("ayrport-service"));

    private static async Task<JsonElement> Status(HttpClient reader, string workspace) =>
        (await reader.PostJsonAsync("/v1/entitlements/availability",
            new { product = "ayrport", workspaceIds = new[] { workspace } }, HttpStatusCode.OK))[0];

    [Fact]
    public async Task Publishing_limits_name_every_cap_and_null_is_unlimited()
    {
        await using var factory = new AccountsApiFactory(new Dictionary<string, string?>
        {
            ["Operator:Subjects:0"] = "sub-operator"
        }, AccountsApiFactory.Catalog(catalog =>
        {
            catalog.Products["ayrport"].Tiers["pro"].Limits!["monthly_delivery_mb"] = null;
        }));
        var admin = new TestUser(factory, "Operator");
        var workspace = (await admin.MeAsync()).GetProperty("workspaces")[0].Str("id");
        using var reader = Reader(factory);
        await admin.Client.PostJsonAsync("/api/operator/grants", new
        {
            requestId = Guid.NewGuid(), action = "grant", product = "ayrport",
            workspaceId = workspace, profile = "pro", reason = "Unmetered delivery"
        }, HttpStatusCode.OK);
        var result = await Status(reader, workspace);
        result.GetProperty("limits").GetProperty("monthly_delivery_mb").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Complimentary_publishing_works_without_Stripe_and_only_loss_is_replayed()
    {
        await using var factory = Create();
        var admin = new TestUser(factory, "Operator");
        var owner = new TestUser(factory, "Editor");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        using var reader = Reader(factory);
        var grant = new
        {
            requestId = Guid.NewGuid(), action = "grant", product = "ayrport",
            workspaceId = workspace, profile = "pro", reason = "Independent host"
        };
        const string url = "/api/operator/grants";
        await owner.Client.PostJsonAsync(url, grant, HttpStatusCode.Forbidden);
        await admin.Client.PostJsonAsync(url, grant, HttpStatusCode.OK);
        await admin.Client.PostJsonAsync(url, grant, HttpStatusCode.OK);
        await admin.Client.PostJsonAsync(url, grant with { reason = "Changed" }, HttpStatusCode.Conflict);
        factory.Time.Advance(TimeSpan.FromDays(3));
        var state = await Status(reader, workspace);
        state.Str("workspaceState").Should().Be("active");
        state.GetProperty("canServe").GetBoolean().Should().BeTrue();
        state.GetProperty("permanent").GetBoolean().Should().BeTrue();
        state.GetProperty("paidThrough").ValueKind.Should().Be(JsonValueKind.Null);
        var revoke = new { requestId = Guid.NewGuid(), action = "revoke", product = "ayrport",
            workspaceId = workspace, reason = "Revoked access" };
        (await admin.Client.PostJsonAsync(url, revoke, HttpStatusCode.Forbidden)).Code().Should().Be("sign-in-needed");
        admin = new TestUser(factory, "Operator");
        await admin.Client.PostJsonAsync(url, revoke, HttpStatusCode.OK);
        await admin.Client.PostJsonAsync(url, revoke, HttpStatusCode.OK);
        await admin.Client.PostJsonAsync(url, grant, HttpStatusCode.OK);
        factory.Time.Advance(TimeSpan.FromHours(49));
        var denied = await Status(reader, workspace);
        denied.Str("workspaceState").Should().Be("active");
        denied.GetProperty("canServe").GetBoolean().Should().BeFalse();
        (await Status(reader, "bad-id")).Str("workspaceState").Should().Be("unknown");
        var feed = await reader.GetJsonAsync("/v1/entitlements/events");
        feed.GetProperty("events").GetArrayLength().Should().Be(1);
        (await reader.GetJsonAsync("/v1/entitlements/events")).GetProperty("events")
            .GetArrayLength().Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retention_never_starts_at_an_earlier_lapse_after_a_change_of_coverage(bool grantFirst)
    {
        await using var setup = BillingSetup.Create(new() { ["Operator:Subjects:0"] = "sub-operator" },
            services: AccountsApiFactory.NoFreePublishing);
        var app = setup.Factory;
        var owner = new TestUser(app, "Owner");
        var admin = new TestUser(app, "Operator");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        using var reader = Reader(app);
        Task<JsonElement> Grant(DateTimeOffset? expiry) => admin.Client.PostJsonAsync("/api/operator/grants", new
        {
            requestId = Guid.NewGuid(), action = "grant", product = "ayrport", workspaceId = workspace,
            profile = "pro", expiresAt = expiry, reason = "Independent host"
        }, HttpStatusCode.OK);

        if (grantFirst)
            await Grant(app.Time.GetUtcNow().AddDays(1));
        await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        await owner.Client.PostJsonAsync($"/api/workspaces/{workspace}/billing/cancel", null, HttpStatusCode.OK);
        var paidThrough = (await Status(reader, workspace)).GetProperty("paidThrough").GetDateTimeOffset();
        app.Time.Advance(paidThrough - app.Time.GetUtcNow() - TimeSpan.FromHours(1));
        if (!grantFirst)
        {
            admin = new TestUser(app, "Operator");
            await Grant(null);
        }
        (await Status(reader, workspace)).Str("grantSource").Should().Be("subscription");
        app.Time.Advance(TimeSpan.FromHours(1));

        if (!grantFirst)
        {
            app.Time.Advance(TimeSpan.FromDays(120));
            (await Status(reader, workspace)).Str("grantSource").Should().Be("manual");
            admin = new TestUser(app, "Operator");
            await admin.Client.PostJsonAsync("/api/operator/grants", new
            {
                requestId = Guid.NewGuid(), action = "revoke", product = "ayrport", workspaceId = workspace,
                reason = "End complimentary publishing"
            }, HttpStatusCode.OK);
        }

        var status = await Status(reader, workspace);
        status.GetProperty("canServe").GetBoolean().Should().BeFalse();
        status.GetProperty("paidThrough").GetDateTimeOffset().Should().Be(paidThrough);
        status.GetProperty("endedAt").GetDateTimeOffset().Should().Be(app.Time.GetUtcNow());
    }

    [Fact]
    public async Task Expiry_is_exclusive_and_records_the_original_deadline_after_a_delayed_poll()
    {
        await using var factory = Create();
        var admin = new TestUser(factory, "Operator");
        var workspace = (await admin.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var end = factory.Time.GetUtcNow().AddDays(1);
        await admin.Client.PostJsonAsync("/api/operator/grants", new
        {
            requestId = Guid.NewGuid(), action = "grant", product = "ayrport",
            workspaceId = workspace, profile = "pro", expiresAt = end, reason = "Trial"
        }, HttpStatusCode.OK);
        using var reader = Reader(factory);
        (await Status(reader, workspace)).GetProperty("validUntil").GetDateTimeOffset().Should().Be(end);
        factory.Time.Advance(TimeSpan.FromDays(1));
        (await Status(reader, workspace)).GetProperty("canServe").GetBoolean().Should().BeFalse();
        factory.Time.Advance(TimeSpan.FromHours(25));
        var events = (await reader.GetJsonAsync("/v1/entitlements/events")).GetProperty("events");
        events.GetArrayLength().Should().Be(1);
        events[0].GetProperty("effectiveAt").GetDateTimeOffset().Should().Be(end);
        (await Status(reader, workspace)).Str("workspaceState").Should().Be("active");
    }
}
