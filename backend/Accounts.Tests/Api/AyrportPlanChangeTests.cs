using System.Net;
using System.Text.Json;
using Accounts.Application.Billing;
using Accounts.Tests.TestSupport;
using FluentAssertions;

namespace Accounts.Tests.Api;

/// <summary>
/// Plan changes (<c>/billing/changes</c>) as Ayrport sees them through the entitlement API and its serving-loss feed,
/// against the in-memory Stripe (<see cref="FakeStripe"/>): stripe-mock answers every read with the same sample, so these
/// transitions can't be run against it. Increases apply now and serve at once; a decrease that drops publishing waits
/// for renewal and ends serving at the period end; a decrease the worker applies after Stripe already renewed ends it
/// when applied; moving between plans that publish never loses serving.
/// </summary>
public sealed class AyrportPlanChangeTests
{
    private static HttpClient Ayrport(AccountsApiFactory factory) =>
        factory.ClientFor(TestTokens.Service("ayrport-service"));

    private static async Task<JsonElement> AvailabilityAsync(HttpClient service, string workspace) =>
        (await service.PostJsonAsync("/v1/entitlements/availability",
            new { product = "ayrport", workspaceIds = new[] { workspace } }, HttpStatusCode.OK))[0];

    private static async Task<JsonElement> EventsAsync(HttpClient service) =>
        (await service.GetJsonAsync("/v1/entitlements/events?after=0")).GetProperty("events");

    private static Task<JsonElement> ChangeAsync(TestUser owner, string workspace, object plan,
        HttpStatusCode expected = HttpStatusCode.OK) =>
        owner.Client.ConfirmPlanAsync($"/api/workspaces/{workspace}/billing/changes", plan, expected);

    private static DateTimeOffset Utc(DateTime at) => new(DateTime.SpecifyKind(at, DateTimeKind.Utc));

    private static void At(BillingSetup setup, DateTimeOffset at) => setup.Factory.Time.Advance(at - setup.Factory.Time.GetUtcNow());

    /// <summary>Stripe renews: the period advances, and the renewal invoice (subscription_cycle) is paid.</summary>
    private static async Task RenewAndPayAsync(BillingSetup setup, FakeStripe.FakeSubscription subscription)
    {
        setup.Stripe.Renew(subscription);
        setup.Stripe.Invoices[$"in_{subscription.Id}"] = new StripeInvoice($"in_{subscription.Id}", "paid", subscription.Id,
            [subscription.PeriodEnd], "subscription_cycle");
        (await setup.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        (await setup.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");
    }

    private static void ShouldServe(JsonElement availability, DateTimeOffset through, bool team)
    {
        availability.GetProperty("canServe").GetBoolean().Should().BeTrue();
        availability.GetProperty("paidThrough").GetDateTimeOffset().Should().Be(through);
        availability.GetProperty("validUntil").GetDateTimeOffset().Should().Be(through);
        var limits = availability.GetProperty("limits");
        var gameLimit = team ? 4000 : 2000;
        limits.GetProperty("games").GetInt32().Should().Be(gameLimit);
        limits.GetProperty("published_games").GetInt32().Should().Be(gameLimit);
        limits.GetProperty("retained_bytes_mb").GetInt32().Should().Be(team ? 102400 : 51200);
        limits.GetProperty("monthly_delivery_mb").GetInt32().Should().Be(team ? 102400 : 51200);
        limits.GetProperty("upload_bytes_mb").GetInt32().Should().Be(256);
    }

    /// <summary>
    /// Ayrport's plans include no usage of their own, so its AI takes from what a workspace has for every app. In a Team
    /// without a plan that is what the person who asks has, and a Team with Ayrport's plan needs credit or on-demand usage.
    /// </summary>
    [Theory]
    [InlineData(false, null, "5.000000")]
    [InlineData(false, "ayrport", "5.000000")]
    [InlineData(false, "all-apps", "30.000000")]
    [InlineData(true, null, "0.000000")]
    [InlineData(true, "ayrport", "0.000000")]
    [InlineData(true, "all-apps", "25.000000")]
    public async Task Its_AI_counts_against_the_usage_a_workspace_has_anyway(bool team, string? plan, string included)
    {
        await using var setup = BillingSetup.Create();
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = team ? (await owner.CreateTeamAsync("Studio", "studio")).Str("id")
            : (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        if (plan is not null) await setup.SubscribeAsync(owner, workspace, plan, team ? "team" : "pro");
        (await owner.Client.GetJsonAsync($"/api/workspaces/{workspace}/usage")).GetProperty("pool").Str("availableUsd").Should().Be(included);

        var service = Ayrport(setup.Factory);
        var question = new { workspaceId = workspace, product = "ayrport", accountSub = owner.Sub, meter = "ai_tokens", quantity = 10_000, idempotencyKey = "studio-1" };
        if (team && plan == "ayrport")
        {
            (await service.PostJsonAsync("/v1/usage/reservations", question, HttpStatusCode.PaymentRequired)).Code().Should().Be("usage-limit");
            return;
        }
        var hold = await service.PostJsonAsync("/v1/usage/reservations", question, HttpStatusCode.Created);
        (await service.PostJsonAsync($"/v1/usage/reservations/{hold.Str("reservationId")}/commit", new { quantity = 2_000 }, HttpStatusCode.OK))
            .Str("chargedUsd").Should().Be("0.003300");
        var payer = team && plan is null ? (await owner.MeAsync()).GetProperty("workspaces").EnumerateArray()
            .Single(own => own.Str("kind") == "personal").Str("id") : workspace;
        (await owner.Client.GetJsonAsync($"/api/workspaces/{payer}/usage")).GetProperty("recent").EnumerateArray().Single()
            .Str("meter").Should().Be("ayrport.ai_tokens");
    }

    [Theory]
    [InlineData("ayrport", "pro")]
    [InlineData("all-apps", "pro")]
    [InlineData("ayrport", "team")]
    [InlineData("all-apps", "team")]
    public async Task Annual_plans_keep_their_workspace_allowances_through_renewal(string product, string tier)
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var team = tier == "team";
        var workspace = team ? (await owner.CreateTeamAsync("Studio", "studio")).Str("id")
            : (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, workspace, product, tier, "yearly", team ? 3 : null);
        var service = Ayrport(setup.Factory);
        ShouldServe(await AvailabilityAsync(service, workspace), Utc(subscription.PeriodEnd), team);
        At(setup, Utc(subscription.PeriodEnd));
        await RenewAndPayAsync(setup, subscription);
        ShouldServe(await AvailabilityAsync(service, workspace), Utc(subscription.PeriodEnd), team);
        setup.Stripe.Updates.Should().BeEmpty();
        (await EventsAsync(service)).GetArrayLength().Should().Be(0);
    }

    /// <summary>
    /// Adding Ayrport to a paid plan is an increase: invoiced at once, and the workspace serves through the period it
    /// already paid for, with no token refresh or webhook needed.
    /// </summary>
    [Fact]
    public async Task Adding_Ayrport_to_a_paid_plan_serves_at_once_through_the_paid_period()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, workspace, "arxtic", "pro");
        var service = Ayrport(setup.Factory);
        var periodEnd = Utc(subscription.PeriodEnd);

        var before = await AvailabilityAsync(service, workspace);
        before.GetProperty("canServe").GetBoolean().Should().BeFalse("Pro · Arxtic doesn't publish games");
        before.GetProperty("paidThrough").GetDateTimeOffset().Should().Be(periodEnd, "the latest period a paid invoice covers");
        before.GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null);
        before.GetProperty("limits").GetProperty("games").GetInt32().Should().Be(0);

        setup.Factory.Time.Advance(TimeSpan.FromDays(10));
        var preview = await owner.Client.PostJsonAsync($"/api/workspaces/{workspace}/billing/changes/preview",
            new { products = new[] { "arxtic", "ayrport" }, interval = "monthly" }, HttpStatusCode.OK);
        preview.Str("when").Should().Be("now");
        var changed = await ChangeAsync(owner, workspace, new { products = new[] { "arxtic", "ayrport" }, interval = "monthly" });
        changed.GetProperty("subscription").GetProperty("plan").Str("label").Should().Be("Pro · Arxtic + Ayrport · Monthly");
        setup.Stripe.Updates.Last().Update.ProrationBehavior.Should().Be("always_invoice");

        ShouldServe(await AvailabilityAsync(service, workspace), periodEnd, team: false);
        (await service.PostJsonAsync("/v1/entitlements/workspaces", new { product = "ayrport", accountSub = owner.Sub }, HttpStatusCode.OK))[0]
            .GetProperty("canPublish").GetBoolean().Should().BeTrue();
        (await EventsAsync(service)).GetArrayLength().Should().Be(0);
    }

    /// <summary>
    /// Dropping Ayrport is a decrease: scheduled for renewal, serving goes on until the period end (also after the
    /// worker applies it to Stripe half an hour early, from the retained items), and ends exactly then, with one loss
    /// at the period end. The renewal Stripe then charges doesn't bring serving back.
    /// </summary>
    [Fact]
    public async Task Dropping_Ayrport_at_renewal_serves_until_the_period_end_then_records_one_loss_there()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        await ChangeAsync(owner, workspace, new { products = new[] { "ayrport", "arxtic" }, interval = "monthly" });
        var service = Ayrport(setup.Factory);
        var periodEnd = Utc(subscription.PeriodEnd);

        var updates = setup.Stripe.Updates.Count;
        var pending = await ChangeAsync(owner, workspace, new { products = new[] { "arxtic" }, interval = "monthly" });
        setup.Stripe.Updates.Should().HaveCount(updates, "a decrease waits for renewal");
        pending.GetProperty("subscription").GetProperty("pendingEffectiveAt").GetDateTime().Should().Be(subscription.PeriodEnd);
        ShouldServe(await AvailabilityAsync(service, workspace), periodEnd, team: false);

        // The worker applies it to Stripe shortly before the period end; the paid items are retained until then.
        At(setup, periodEnd.AddMinutes(-30));
        (await setup.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);
        subscription.Items.Select(i => i.Price.LookupKey).Should().Equal("arxtic_pro_monthly");
        ShouldServe(await AvailabilityAsync(service, workspace), periodEnd, team: false);
        (await EventsAsync(service)).GetArrayLength().Should().Be(0);

        // The period end: serving ends at that instant, before any word from Stripe, and the feed says so.
        At(setup, periodEnd);
        var ended = await AvailabilityAsync(service, workspace);
        ended.GetProperty("canServe").GetBoolean().Should().BeFalse("paid-through is exclusive");
        ended.GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null);
        ended.GetProperty("limits").GetProperty("games").GetInt32().Should().Be(0);
        var events = await EventsAsync(service);
        events.GetArrayLength().Should().Be(1);
        events[0].Str("workspaceId").Should().Be(workspace);
        events[0].GetProperty("effectiveAt").GetDateTimeOffset().Should().Be(periodEnd);

        // Stripe renews Pro · Arxtic: no serving, no second loss.
        At(setup, periodEnd.AddMinutes(5));
        await RenewAndPayAsync(setup, subscription);
        var renewed = await AvailabilityAsync(service, workspace);
        renewed.GetProperty("canServe").GetBoolean().Should().BeFalse();
        renewed.GetProperty("paidThrough").GetDateTimeOffset().Should().Be(Utc(subscription.PeriodEnd));
        (await EventsAsync(service)).GetArrayLength().Should().Be(1);
        await setup.RunAsync(new RefreshTimedEntitlementsCommand());
        (await EventsAsync(service)).GetArrayLength().Should().Be(1, "nor does the billing worker's pass");
    }

    /// <summary>
    /// The worker was down over the boundary: Stripe renewed with Ayrport, and the invoice was paid. The decrease then
    /// applied takes publishing away mid-period (the overcharge is credited), so serving ends when it is applied.
    /// </summary>
    [Fact]
    public async Task A_decrease_applied_after_Stripe_renewed_ends_serving_when_applied()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        await ChangeAsync(owner, workspace, new { products = new[] { "ayrport", "arxtic" }, interval = "monthly" });
        await ChangeAsync(owner, workspace, new { products = new[] { "arxtic" }, interval = "monthly" });
        var service = Ayrport(setup.Factory);

        At(setup, Utc(subscription.PeriodEnd).AddMinutes(5));
        await RenewAndPayAsync(setup, subscription);
        var newEnd = Utc(subscription.PeriodEnd);
        ShouldServe(await AvailabilityAsync(service, workspace), newEnd, team: false);
        (await EventsAsync(service)).GetArrayLength().Should().Be(0, "the renewal covered serving before the decrease applied");

        At(setup, Utc(subscription.PeriodStart).AddHours(2));
        var appliedAt = setup.Factory.Time.GetUtcNow();
        (await setup.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);
        setup.Stripe.Updates.Last().Update.ProrationBehavior.Should().Be("create_prorations");

        var lost = await AvailabilityAsync(service, workspace);
        lost.GetProperty("canServe").GetBoolean().Should().BeFalse();
        lost.GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null);
        var events = await EventsAsync(service);
        events.GetArrayLength().Should().Be(1);
        events[0].GetProperty("effectiveAt").GetDateTimeOffset().Should().Be(appliedAt);
    }

    /// <summary>
    /// Between plans that all publish, nothing is lost: Pro · Ayrport to All Apps (now; a declined attempt first changes
    /// nothing), monthly to yearly (now, a new paid period at once), and back from All Apps to Ayrport alone at the
    /// yearly renewal.
    /// </summary>
    [Fact]
    public async Task Moving_between_plans_that_publish_never_loses_serving()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        var service = Ayrport(setup.Factory);
        var monthEnd = Utc(subscription.PeriodEnd);

        setup.Stripe.DeclineNextUpdate = true;
        (await ChangeAsync(owner, workspace, new { products = new[] { "all-apps" }, interval = "monthly" }, HttpStatusCode.PaymentRequired))
            .Code().Should().Be("payment-failed");
        ShouldServe(await AvailabilityAsync(service, workspace), monthEnd, team: false);

        await ChangeAsync(owner, workspace, new { products = new[] { "all-apps" }, interval = "monthly" });
        subscription.Items.Select(i => i.Price.LookupKey).Should().Equal("all_apps_pro_monthly");
        ShouldServe(await AvailabilityAsync(service, workspace), monthEnd, team: false);

        setup.Factory.Time.Advance(TimeSpan.FromDays(3));
        await ChangeAsync(owner, workspace, new { products = new[] { "all-apps" }, interval = "yearly" });
        var yearEnd = Utc(subscription.PeriodEnd);
        yearEnd.Should().BeAfter(monthEnd.AddMonths(6), "an interval change starts a new, yearly period");
        ShouldServe(await AvailabilityAsync(service, workspace), yearEnd, team: false);

        var pending = await ChangeAsync(owner, workspace, new { products = new[] { "ayrport" }, interval = "yearly" });
        pending.GetProperty("subscription").GetProperty("pending").Str("label").Should().Be("Pro · Ayrport · Yearly");
        At(setup, yearEnd.AddMinutes(-30));
        (await setup.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);
        subscription.Items.Select(i => i.Price.LookupKey).Should().Equal("ayrport_pro_yearly");
        ShouldServe(await AvailabilityAsync(service, workspace), yearEnd, team: false);

        At(setup, yearEnd.AddMinutes(1));
        await RenewAndPayAsync(setup, subscription);
        ShouldServe(await AvailabilityAsync(service, workspace), Utc(subscription.PeriodEnd), team: false);
        (await EventsAsync(service)).GetArrayLength().Should().Be(0);
    }

    /// <summary>
    /// Both Team plans keep the same Ayrport limits per workspace when seats decrease.
    /// The renewal is pending until payment arrives, with no serving loss recorded.
    /// </summary>
    [Theory]
    [InlineData("ayrport")]
    [InlineData("all-apps")]
    public async Task A_seat_decrease_on_Team_keeps_Ayrport_limits_across_the_renewal(string product)
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Studio", "studio")).Str("id");
        var subscription = await setup.SubscribeAsync(owner, team, product, "team", seats: 3);
        var service = Ayrport(setup.Factory);
        ShouldServe(await AvailabilityAsync(service, team), Utc(subscription.PeriodEnd), team: true);

        await ChangeAsync(owner, team, new { products = new[] { product }, interval = "monthly", seats = 1 });
        At(setup, Utc(subscription.PeriodEnd).AddMinutes(-30));
        (await setup.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);
        subscription.Items.Single().Quantity.Should().Be(1);
        ShouldServe(await AvailabilityAsync(service, team), Utc(subscription.PeriodEnd), team: true);

        // Past the period end before Stripe's renewal arrives: the retained seats have run out, but the plan still
        // publishes, so the renewal is pending, not lost.
        At(setup, Utc(subscription.PeriodEnd).AddMinutes(1));
        (await AvailabilityAsync(service, team)).GetProperty("canServe").GetBoolean().Should().BeFalse("nothing covers this moment yet");
        (await EventsAsync(service)).GetArrayLength().Should().Be(0);
        await RenewAndPayAsync(setup, subscription);
        ShouldServe(await AvailabilityAsync(service, team), Utc(subscription.PeriodEnd), team: true);
        (await EventsAsync(service)).GetArrayLength().Should().Be(0);
    }
}
