using System.Net;
using System.Text.Json;
using Accounts.Application.Billing;
using Accounts.Tests.TestSupport;
using FluentAssertions;

namespace Accounts.Tests.Api;

/// <summary>
/// The serving-loss feed (<c>GET /v1/entitlements/events</c>) and the coverage it follows: a paid period, a renewal
/// whose invoice is still Stripe's draft, a pending renewal past the period end (no loss until Stripe decides), and the
/// ends that are losses (a cancellation at the period end, a failed renewal payment, an ended subscription, a deleted
/// workspace).
/// </summary>
public sealed class ServingLossFeedTests
{
    private static HttpClient Ayrport(AccountsApiFactory factory) =>
        factory.ClientFor(TestTokens.Service("ayrport-service"));

    private static async Task<JsonElement> AvailabilityAsync(HttpClient service, string workspace) =>
        (await service.PostJsonAsync("/v1/entitlements/availability",
            new { product = "ayrport", workspaceIds = new[] { workspace } }, HttpStatusCode.OK))[0];

    private static async Task<DateTimeOffset> PaidThroughAsync(HttpClient service, string workspace) =>
        (await AvailabilityAsync(service, workspace)).GetProperty("paidThrough").GetDateTimeOffset();

    private static async Task<JsonElement> EventsAsync(HttpClient service) =>
        (await service.GetJsonAsync("/v1/entitlements/events?after=0")).GetProperty("events");

    private static DateTimeOffset Utc(DateTime at) => new(DateTime.SpecifyKind(at, DateTimeKind.Utc));

    /// <summary>Stripe renews at the period end and holds the renewal invoice as a draft for about an hour.</summary>
    private static async Task RenewWithDraftInvoiceAsync(BillingSetup setup, FakeStripe.FakeSubscription subscription)
    {
        setup.Stripe.Renew(subscription);
        SetInvoice(setup, subscription, "draft");
        (await setup.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription)))
            .Should().Be("applied");
    }

    private static void SetInvoice(BillingSetup setup, FakeStripe.FakeSubscription subscription, string status) =>
        setup.Stripe.Invoices[$"in_{subscription.Id}"] = new StripeInvoice($"in_{subscription.Id}", status, subscription.Id,
            [subscription.PeriodEnd], "subscription_cycle");

    private static async Task CancelAtPeriodEndAsync(TestUser owner, string workspace) =>
        await owner.Client.PostJsonAsync($"/api/workspaces/{workspace}/billing/cancel", null, HttpStatusCode.OK);

    [PostgresFact]
    public async Task Concurrent_postgres_pollers_materialize_one_durable_loss()
    {
        await using var database = TemporaryDatabase.Create();
        await using var setup = BillingSetup.Create(postgresConnectionString: database.ConnectionString);
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        await CancelAtPeriodEndAsync(owner, workspace);
        var service = Ayrport(setup.Factory);
        var paid = await PaidThroughAsync(service, workspace);
        setup.Factory.Time.Advance(paid - setup.Factory.Time.GetUtcNow());

        var pages = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            service.GetJsonAsync("/v1/entitlements/events?after=0")));
        pages.Should().OnlyContain(page => page.GetProperty("events").GetArrayLength() == 1);
        (await database.ScalarAsync("SELECT count(*) FROM \"ServingLossEvents\"")).Should().Be(1);
        (await database.ScalarAsync("SELECT count(*) FROM \"ServingDeadlines\""))
            .Should().Be(0);
    }

    /// <summary>A scheduled cancellation ends serving at the period end, recorded when the feed is read then.</summary>
    [Fact]
    public async Task Deadline_is_materialized_once_at_paid_expiry_and_cursor_replays_safely()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        await CancelAtPeriodEndAsync(owner, workspace);
        var service = Ayrport(setup.Factory);
        var deadline = await PaidThroughAsync(service, workspace);

        var before = await service.GetJsonAsync("/v1/entitlements/events?after=0");
        before.GetProperty("events").GetArrayLength().Should().Be(0);
        setup.Factory.Time.Advance(deadline - setup.Factory.Time.GetUtcNow());

        var page = await service.GetJsonAsync("/v1/entitlements/events?after=0");
        page.GetProperty("events").GetArrayLength().Should().Be(1);
        page.EnumerateObject().Select(p => p.Name).Should().Equal("events", "nextCursor");
        var loss = page.GetProperty("events")[0];
        loss.EnumerateObject().Select(p => p.Name).Should().Equal("id", "workspaceId", "product", "kind", "effectiveAt");
        loss.Str("workspaceId").Should().Be(workspace);
        loss.Str("product").Should().Be("ayrport");
        loss.Str("kind").Should().Be("serving_lost");
        loss.GetProperty("effectiveAt").GetDateTimeOffset().Should().Be(deadline);
        var cursor = page.GetProperty("nextCursor").GetInt64();
        cursor.Should().BePositive();
        (await service.GetJsonAsync($"/v1/entitlements/events?after={cursor}"))
            .GetProperty("events").GetArrayLength().Should().Be(0);
        (await service.GetJsonAsync("/v1/entitlements/events?after=0"))
            .GetProperty("events").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Renewal_before_deadline_replaces_it_without_a_loss()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        var oldEnd = subscription.PeriodEnd;
        setup.Factory.Time.Advance(new DateTimeOffset(oldEnd, TimeSpan.Zero) -
                                   setup.Factory.Time.GetUtcNow() - TimeSpan.FromSeconds(1));
        setup.Stripe.Renew(subscription);
        (await setup.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");
        setup.Factory.Time.Advance(TimeSpan.FromSeconds(1));

        var page = await Ayrport(setup.Factory).GetJsonAsync("/v1/entitlements/events?after=0");
        page.GetProperty("events").GetArrayLength().Should().Be(0);
    }

    /// <summary>
    /// Stripe's real order at renewal: the period advances while the invoice is a draft for about an hour, then it is
    /// paid. Serving is covered through the new period from the renewal on, and nothing is lost.
    /// </summary>
    [Fact]
    public async Task A_renewal_paid_within_its_draft_hour_keeps_serving_and_records_no_loss()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        var service = Ayrport(setup.Factory);
        setup.Factory.Time.Advance(Utc(subscription.PeriodEnd) - setup.Factory.Time.GetUtcNow());

        await RenewWithDraftInvoiceAsync(setup, subscription);
        var newEnd = Utc(subscription.PeriodEnd);
        var drafted = await AvailabilityAsync(service, workspace);
        drafted.GetProperty("canServe").GetBoolean().Should().BeTrue("the draft hour is covered");
        drafted.GetProperty("paidThrough").GetDateTimeOffset().Should().Be(newEnd);
        drafted.GetProperty("validUntil").GetDateTimeOffset().Should().Be(newEnd);
        (await service.PostJsonAsync("/v1/entitlements/workspaces",
                new { product = "ayrport", accountSub = owner.Sub }, HttpStatusCode.OK))[0]
            .GetProperty("canPublish").GetBoolean().Should().BeTrue();
        (await EventsAsync(service)).GetArrayLength().Should().Be(0);

        setup.Factory.Time.Advance(TimeSpan.FromMinutes(59));
        (await AvailabilityAsync(service, workspace)).GetProperty("canServe").GetBoolean().Should().BeTrue();
        (await EventsAsync(service)).GetArrayLength().Should().Be(0);

        SetInvoice(setup, subscription, "paid");
        (await setup.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");
        var paid = await AvailabilityAsync(service, workspace);
        paid.GetProperty("canServe").GetBoolean().Should().BeTrue();
        paid.GetProperty("paidThrough").GetDateTimeOffset().Should().Be(newEnd);
        (await EventsAsync(service)).GetArrayLength().Should().Be(0);
    }

    /// <summary>
    /// The renewal's payment fails at the end of the draft hour (Stripe: past due). Serving ends then, with one loss at
    /// that moment and the last paid period's end as <c>paidThrough</c>; a later payment covers serving again, but the
    /// loss stands (Ayrport republishes deliberately).
    /// </summary>
    [Fact]
    public async Task A_renewal_whose_payment_fails_stops_serving_and_records_one_loss_at_the_failure()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        var service = Ayrport(setup.Factory);
        var oldEnd = Utc(subscription.PeriodEnd);
        setup.Factory.Time.Advance(oldEnd - setup.Factory.Time.GetUtcNow());
        await RenewWithDraftInvoiceAsync(setup, subscription);
        var newEnd = Utc(subscription.PeriodEnd);
        (await AvailabilityAsync(service, workspace)).GetProperty("canServe").GetBoolean().Should().BeTrue();

        setup.Factory.Time.Advance(TimeSpan.FromHours(1));
        var failedAt = setup.Factory.Time.GetUtcNow();
        subscription.Status = "past_due";
        SetInvoice(setup, subscription, "open");
        (await setup.SendEventAsync("invoice.payment_failed", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");

        var failed = await AvailabilityAsync(service, workspace);
        failed.GetProperty("canServe").GetBoolean().Should().BeFalse("no past-due grace for serving");
        failed.GetProperty("paidThrough").GetDateTimeOffset().Should().Be(oldEnd, "the last paid period's end");
        failed.GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null);
        (await service.PostJsonAsync("/v1/entitlements/workspaces",
                new { product = "ayrport", accountSub = owner.Sub }, HttpStatusCode.OK))[0]
            .GetProperty("canPublish").GetBoolean().Should().BeFalse();
        var events = await EventsAsync(service);
        events.GetArrayLength().Should().Be(1);
        events[0].Str("workspaceId").Should().Be(workspace);
        events[0].Str("kind").Should().Be("serving_lost");
        events[0].GetProperty("effectiveAt").GetDateTimeOffset().Should().Be(failedAt, "serving ended when the payment failed");

        setup.Factory.Time.Advance(TimeSpan.FromDays(2));
        subscription.Status = "active";
        SetInvoice(setup, subscription, "paid");
        (await setup.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");
        var resumed = await AvailabilityAsync(service, workspace);
        resumed.GetProperty("canServe").GetBoolean().Should().BeTrue();
        resumed.GetProperty("paidThrough").GetDateTimeOffset().Should().Be(newEnd);
        (await EventsAsync(service)).GetArrayLength().Should().Be(1, "the loss stands; the payment adds none");
    }

    /// <summary>
    /// The failure is the first news of the renewal (no webhook during the draft hour): serving ended at the old
    /// period's end, since nothing covered it after that.
    /// </summary>
    [Fact]
    public async Task A_failed_renewal_reported_late_loses_serving_from_the_old_period_end()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        var service = Ayrport(setup.Factory);
        var oldEnd = Utc(subscription.PeriodEnd);

        setup.Factory.Time.Advance(oldEnd - setup.Factory.Time.GetUtcNow() + TimeSpan.FromHours(1));
        setup.Stripe.Renew(subscription);
        subscription.Status = "past_due";
        SetInvoice(setup, subscription, "open");
        (await setup.SendEventAsync("invoice.payment_failed", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");

        var events = await EventsAsync(service);
        events.GetArrayLength().Should().Be(1);
        events[0].GetProperty("effectiveAt").GetDateTimeOffset().Should().Be(oldEnd);
        var failed = await AvailabilityAsync(service, workspace);
        failed.GetProperty("canServe").GetBoolean().Should().BeFalse();
        failed.GetProperty("paidThrough").GetDateTimeOffset().Should().Be(oldEnd);
    }

    /// <summary>
    /// Past the period end without news from Stripe, an active subscription that isn't set to cancel is waiting for its
    /// renewal: serving fails closed meanwhile, but no loss is recorded however often the feed is read. A renewal that
    /// arrives covers serving again; a subscription Stripe ends instead loses it from the old period's end.
    /// </summary>
    [Theory]
    [InlineData("renews")]
    [InlineData("ends")]
    public async Task A_pending_renewal_is_no_loss_until_Stripe_decides(string outcome)
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        var service = Ayrport(setup.Factory);
        var oldEnd = Utc(subscription.PeriodEnd);

        setup.Factory.Time.Advance(oldEnd - setup.Factory.Time.GetUtcNow() + TimeSpan.FromMinutes(5));
        (await EventsAsync(service)).GetArrayLength().Should().Be(0);
        var waiting = await AvailabilityAsync(service, workspace);
        waiting.GetProperty("canServe").GetBoolean().Should().BeFalse("nothing covers this moment yet");
        waiting.GetProperty("paidThrough").GetDateTimeOffset().Should().Be(oldEnd, "lapsed, not unknown");
        setup.Factory.Time.Advance(TimeSpan.FromHours(2));
        (await EventsAsync(service)).GetArrayLength().Should().Be(0);

        if (outcome == "renews")
        {
            await RenewWithDraftInvoiceAsync(setup, subscription);
            var renewed = await AvailabilityAsync(service, workspace);
            renewed.GetProperty("canServe").GetBoolean().Should().BeTrue();
            renewed.GetProperty("paidThrough").GetDateTimeOffset().Should().Be(Utc(subscription.PeriodEnd));
            (await EventsAsync(service)).GetArrayLength().Should().Be(0);
        }
        else
        {
            subscription.Status = "canceled";
            (await setup.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(subscription)))
                .Should().Be("applied");
            var events = await EventsAsync(service);
            events.GetArrayLength().Should().Be(1);
            events[0].GetProperty("effectiveAt").GetDateTimeOffset().Should().Be(oldEnd);
        }
    }

    [Fact]
    public async Task Immediate_cancellation_and_workspace_deletion_emit_durable_losses()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var team = (await owner.CreateTeamAsync("Studio")).Str("id");
        var subscription = await setup.SubscribeAsync(owner, personal, "ayrport", "pro");
        var service = Ayrport(setup.Factory);

        subscription.Status = "canceled";
        (await setup.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(subscription)))
            .Should().Be("applied");
        await owner.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);
        var page = await service.GetJsonAsync("/v1/entitlements/events?after=0");
        page.GetProperty("events").GetArrayLength().Should().Be(2);
        page.GetProperty("events").EnumerateArray().Select(e => e.Str("workspaceId"))
            .Should().BeEquivalentTo([personal, team]);
        (await setup.Factory.ClientFor(TestTokens.Service("chaox-service"))
            .GetJsonAsync("/v1/entitlements/events?after=0"))
            .GetProperty("events").GetArrayLength().Should().Be(0, "an app only hears about its own losses");
    }

    [Fact]
    public async Task Deleting_a_team_emits_one_loss_at_once_and_then_answers_it_as_unknown()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Studio")).Str("id");
        await setup.SubscribeAsync(owner, team, "ayrport", "team", seats: 1);
        // A team with a live subscription can only be deleted once it is set to cancel; it still serves until then.
        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/cancel", null, HttpStatusCode.OK);
        var service = Ayrport(setup.Factory);
        var before = await service.GetJsonAsync("/v1/entitlements/events?after=0&limit=100");
        before.GetProperty("events").GetArrayLength().Should().Be(0);
        var cursor = before.GetProperty("nextCursor").GetInt64();

        await owner.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);

        var page = await service.GetJsonAsync($"/v1/entitlements/events?after={cursor}&limit=100");
        var events = page.GetProperty("events");
        events.GetArrayLength().Should().Be(1, "one serving_lost for the deletion, however many changes it made");
        events[0].Str("workspaceId").Should().Be(team);
        events[0].Str("kind").Should().Be("serving_lost");
        events[0].GetProperty("effectiveAt").GetDateTimeOffset().Should().Be(setup.Factory.Time.GetUtcNow());
        var gone = (await service.PostJsonAsync("/v1/entitlements/availability",
            new { product = "ayrport", workspaceIds = new[] { team } }, HttpStatusCode.OK))[0];
        gone.GetProperty("canServe").GetBoolean().Should().BeFalse();
        gone.GetProperty("paidThrough").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        gone.GetProperty("validUntil").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public async Task Paging_follows_the_cursor_and_refuses_bad_parameters()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var teams = new List<string>();
        for (var i = 0; i < 3; i++)
            teams.Add((await owner.CreateTeamAsync($"Team {i}")).Str("id"));
        foreach (var team in teams)
            await owner.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);
        var service = Ayrport(setup.Factory);

        var first = await service.GetJsonAsync("/v1/entitlements/events?after=0&limit=2");
        first.GetProperty("events").GetArrayLength().Should().Be(2);
        var cursor = first.GetProperty("nextCursor").GetInt64();
        cursor.Should().Be(first.GetProperty("events")[1].GetProperty("id").GetInt64());
        var second = await service.GetJsonAsync($"/v1/entitlements/events?after={cursor}&limit=2");
        second.GetProperty("events").GetArrayLength().Should().Be(1);
        var last = second.GetProperty("nextCursor").GetInt64();
        var empty = await service.GetJsonAsync($"/v1/entitlements/events?after={last}");
        empty.GetProperty("events").GetArrayLength().Should().Be(0);
        empty.GetProperty("nextCursor").GetInt64().Should().Be(last, "an empty page keeps the cursor");
        first.GetProperty("events").EnumerateArray().Concat(second.GetProperty("events").EnumerateArray())
            .Select(e => e.Str("workspaceId")).Should().Equal(teams);

        (await service.GetJsonAsync("/v1/entitlements/events?after=-1", HttpStatusCode.BadRequest)).Code().Should().Be("validation");
        (await service.GetJsonAsync("/v1/entitlements/events?limit=0", HttpStatusCode.BadRequest)).Code().Should().Be("validation");
        (await service.GetJsonAsync("/v1/entitlements/events?limit=101", HttpStatusCode.BadRequest)).Code().Should().Be("validation");
    }
}
