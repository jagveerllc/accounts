using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Accounts.Application.Billing;
using Accounts.Application.ClaimSync;
using Accounts.Application.Entitlements;
using Accounts.Application.Usage;
using Accounts.Domain.Billing;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Accounts.Tests.Api;

/// <summary>What happens after an answer was lost, a save failed, a refund failed or a maintenance step broke.</summary>
public sealed class BillingRecoveryTests
{
    private static object Seats(int seats, string? revision = null) =>
        new { products = new[] { "chaox" }, seats, interval = "monthly", previewRevision = revision };

    private static async Task<(TestUser Owner, string Team, FakeStripe.FakeSubscription Subscription, string Url)> TeamAsync(BillingSetup s, int seats)
    {
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        return (owner, team, await s.SubscribeAsync(owner, team, "chaox", "team", seats: seats), $"/api/workspaces/{team}/billing/changes");
    }

    private static Task<WorkspaceBilling> RowAsync(BillingSetup s, string workspace) => s.Factory.WithScopeAsync(sp =>
        sp.GetRequiredService<AccountsDbContext>().WorkspaceBillings.AsNoTracking().SingleAsync(b => b.WorkspaceId == workspace));

    [Theory]
    [InlineData("checkout.session.completed", "active", "draft")]
    [InlineData("checkout.session.async_payment_succeeded", "past_due", "open")]
    public async Task Delayed_paid_checkout_does_not_pay_an_unpaid_renewal(string eventType, string status, string invoiceStatus)
    {
        await using var s = BillingSetup.Create();
        var (_, team, subscription, _) = await TeamAsync(s, seats: 5);
        var session = s.Stripe.Sessions.Values.Single();
        var firstEnd = subscription.PeriodEnd;
        (await RowAsync(s, team)).PaidThrough.Should().Be(firstEnd);

        s.Factory.Time.SetUtcNow(firstEnd.AddHours(1));
        s.Stripe.Renew(subscription);
        subscription.Status = status;
        var invoiceId = $"in_{subscription.Id}";
        s.Stripe.Invoices[invoiceId] = new StripeInvoice(invoiceId, invoiceStatus, subscription.Id,
            [subscription.PeriodEnd], "subscription_cycle", [subscription.PeriodStart]);
        (await s.SendEventAsync(eventType, new { id = session.Id, @object = "checkout.session" })).Should().Be("applied");

        var row = await RowAsync(s, team);
        row.CurrentPeriodEnd.Should().Be(subscription.PeriodEnd);
        row.PaidThrough.Should().Be(firstEnd);
        row.AwaitingPeriodPayment.Should().Be(status == "active");
        row.CurrentPeriodUnpaid.Should().Be(status == "past_due");

        subscription.Status = "active";
        s.Stripe.Invoices[invoiceId] = s.Stripe.Invoices[invoiceId] with { Status = "paid" };
        await s.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(subscription));
        (await RowAsync(s, team)).PaidThrough.Should().Be(subscription.PeriodEnd);
    }

    [Fact]
    public async Task Confirming_a_change_again_after_its_answer_was_lost_returns_the_plan_and_charges_once()
    {
        await using var s = BillingSetup.Create();
        var (owner, team, _, url) = await TeamAsync(s, seats: 5);

        var quote = await owner.Client.PostJsonAsync(url + "/preview", Seats(7), HttpStatusCode.OK);
        var increase = Seats(7, quote.Str("previewRevision"));
        await owner.Client.PostJsonAsync(url, increase, HttpStatusCode.OK);
        s.Factory.Time.Advance(TimeSpan.FromSeconds(20));
        var again = await owner.Client.PostJsonAsync(url, increase, HttpStatusCode.OK);
        again.GetProperty("subscription").GetProperty("plan").GetProperty("seats").GetInt32().Should().Be(7);
        s.Stripe.Updates.Should().ContainSingle();

        // The same for a decrease that waits for the renewal, and for dropping it.
        var lower = await owner.Client.PostJsonAsync(url + "/preview", Seats(3), HttpStatusCode.OK);
        var decrease = Seats(3, lower.Str("previewRevision"));
        await owner.Client.PostJsonAsync(url, decrease, HttpStatusCode.OK);
        (await owner.Client.PostJsonAsync(url, decrease, HttpStatusCode.OK)).GetProperty("subscription")
            .GetProperty("pending").GetProperty("seats").GetInt32().Should().Be(3);
        var back = await owner.Client.PostJsonAsync(url + "/preview", Seats(7), HttpStatusCode.OK);
        var drop = Seats(7, back.Str("previewRevision"));
        await owner.Client.PostJsonAsync(url, drop, HttpStatusCode.OK);
        (await owner.Client.PostJsonAsync(url, drop, HttpStatusCode.OK)).GetProperty("subscription")
            .GetProperty("pending").ValueKind.Should().Be(JsonValueKind.Null);
        s.Stripe.Updates.Should().ContainSingle();

        // A quote that is too old stays refused, also when nothing is left to do.
        s.Factory.Time.Advance(TimeSpan.FromMinutes(11));
        (await owner.Client.PostJsonAsync(url, increase, HttpStatusCode.Conflict)).Code().Should().Be("stale-preview");
        (await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().WorkspaceActivities
            .CountAsync(a => a.WorkspaceId == team && a.Action == "billing.plan_changed"))).Should().Be(1);
    }

    [Fact]
    public async Task A_second_decrease_for_the_same_renewal_reaches_stripe_and_the_paid_seats_stay_until_then()
    {
        await using var s = BillingSetup.Create();
        var (owner, team, subscription, url) = await TeamAsync(s, seats: 5);
        await owner.Client.ConfirmPlanAsync(url, Seats(4), HttpStatusCode.OK);
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(-40));
        (await s.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);

        await owner.Client.ConfirmPlanAsync(url, Seats(3), HttpStatusCode.OK);
        (await s.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1, "it has its own idempotency key");
        subscription.Items.Single().Quantity.Should().Be(3);
        s.Stripe.Updates.Should().OnlyContain(u => u.Update.ProrationBehavior == "none");
        var row = await RowAsync(s, team);
        row.PendingItems.Should().BeNull();
        row.RetainedItems!.Single().Quantity.Should().Be(5, "five seats are paid until the period ends");
        row.RetainedUntil.Should().Be(subscription.PeriodEnd);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_change_stripe_already_has_keeps_the_paid_items_until_the_period_ends(bool webhookFirst)
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await s.SubscribeAsync(ada, personal, "chaox", "pro");
        var url = $"/api/workspaces/{personal}/billing/changes";
        await ada.Client.ConfirmPlanAsync(url, new { products = new[] { "chaox", "arxtic" }, interval = "monthly" }, HttpStatusCode.OK);
        await ada.Client.ConfirmPlanAsync(url, new { products = new[] { "chaox" }, interval = "monthly" }, HttpStatusCode.OK);
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(-40));

        // Stripe took the change, and this service then failed to save: the update answers with an error.
        s.Stripe.LoseNextUpdateResponses = 1;
        (await s.RunAsync(new ApplyPendingChangesCommand())).Should().Be(0);
        subscription.Items.Should().ContainSingle(i => !i.Price.Metered);
        if (webhookFirst)
            await s.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription));

        (await s.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);
        (await RowAsync(s, personal)).PendingItems.Should().BeNull();
        var before = await ada.Client.GetJsonAsync($"/api/workspaces/{personal}/entitlements");
        BillingSetup.TierOf(before, "arxtic").Should().Be("pro", "it is paid until the period ends");
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(1));
        BillingSetup.TierOf(await ada.Client.GetJsonAsync($"/api/workspaces/{personal}/entitlements"), "arxtic").Should().Be("free");
    }

    [Theory]
    [InlineData("refund.failed")]
    [InlineData("refund.updated")]
    public async Task A_failed_credit_pack_refund_gives_the_credit_back(string type)
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");
        await s.SubscribeAsync(ada, personal, "chaox", "pro");
        var checkout = await ada.Client.PostJsonAsync($"/api/workspaces/{personal}/billing/credit", new { pack = "credit_pack_50" }, HttpStatusCode.OK);
        var session = FakeStripe.SessionIdFrom(checkout.Str("url"));
        var charge = s.Stripe.CompletePaymentCheckout(session);
        await s.SendEventAsync("checkout.session.completed", new { id = session, @object = "checkout.session", mode = "payment" });
        async Task<string> CreditAsync() =>
            (await ada.Client.GetJsonAsync($"/api/workspaces/{personal}/usage")).GetProperty("pool").Str("creditUsd");

        StripeRefund first = new("re_1", 2000, "succeeded", null) { ChargeId = charge.Id }, second = new("re_2", 1000, "pending", null) { ChargeId = charge.Id };
        s.Stripe.Refunds[charge.PaymentIntentId!] = [first, second];
        s.Stripe.Charges[charge.Id] = charge with { AmountRefundedCents = 3000 };
        (await s.SendEventAsync("charge.refunded", new { id = charge.Id, @object = "charge" })).Should().Be("credit-reversed");
        (await CreditAsync()).Should().Be("20.000000");
        var updated = new { id = "re_2", @object = "refund", charge = charge.Id };
        (await s.SendEventAsync("refund.updated", updated)).Should().Be("nothing-to-reverse");

        // The charge may still show the failed amount; the list of refunds decides.
        s.Stripe.Refunds[charge.PaymentIntentId!] = [first, second with { Status = "failed" }];
        (await s.SendEventAsync(type, updated)).Should().Be("credit-restored");
        (await CreditAsync()).Should().Be("30.000000");
        (await s.SendEventAsync("refund.failed", updated)).Should().Be("nothing-to-reverse", "once per failure, whatever Stripe sends");
        (await CreditAsync()).Should().Be("30.000000");
    }

    [Fact]
    public async Task On_demand_usage_needs_a_limit_above_zero()
    {
        await using var s = BillingSetup.Create();
        var (owner, team, _, _) = await TeamAsync(s, seats: 1);
        var url = $"/api/workspaces/{team}/billing/on-demand";
        (await owner.Client.PutJsonAsync(url, new { enabled = true, spendLimitUsd = 0 }, HttpStatusCode.BadRequest)).Code().Should().Be("validation");
        await owner.Client.PutJsonAsync(url, new { enabled = true, spendLimitUsd = 25 }, HttpStatusCode.OK);
        await owner.Client.PutJsonAsync(url, new { enabled = false, spendLimitUsd = 0 }, HttpStatusCode.OK);
    }

    /// <summary>
    /// Stripe bills on-demand usage through an item of the subscription. A new subscription doesn't have it until someone
    /// turns on-demand usage on again, so nothing may be used beyond the pool before that.
    /// </summary>
    [Fact]
    public async Task Subscribing_again_leaves_on_demand_usage_off_until_it_is_turned_on()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var first = await s.SubscribeAsync(ada, personal, "chaox", "pro");
        var url = $"/api/workspaces/{personal}/billing";
        await ada.Client.PutJsonAsync(url + "/on-demand", new { enabled = true, spendLimitUsd = 50 }, HttpStatusCode.OK);

        first.Status = "canceled";
        await s.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(first));
        (await ada.Client.GetJsonAsync(url)).GetProperty("onDemand").GetProperty("enabled").GetBoolean().Should().BeFalse("Free has no on-demand usage");

        var second = await s.SubscribeAsync(ada, personal, "chaox", "pro");
        second.Items.Should().ContainSingle("checkout buys only the plan");
        var onDemand = (await ada.Client.GetJsonAsync(url)).GetProperty("onDemand");
        onDemand.GetProperty("enabled").GetBoolean().Should().BeFalse();
        onDemand.Str("spendLimitUsd").Should().Be("50.000000", "the old limit is the suggestion");

        // 60 USD is more than the included usage and less than the old limit would allow.
        var chaox = s.Factory.ClientFor(TestTokens.Service("chaox-service"));
        object Usage(string key) => new
        {
            workspaceId = personal, product = "chaox", accountSub = ada.Sub, meter = "cloud_cpu_seconds", quantity = 1_200_000, idempotencyKey = key
        };
        (await chaox.PostJsonAsync("/v1/usage/reservations", Usage("off"), HttpStatusCode.PaymentRequired)).Code().Should().Be("usage-limit");
        await ada.Client.PutJsonAsync(url + "/on-demand", new { enabled = true, spendLimitUsd = 50 }, HttpStatusCode.OK);
        second.Items.Should().Contain(i => i.Price.Metered);
        await chaox.PostJsonAsync("/v1/usage/reservations", Usage("on"), HttpStatusCode.Created);
    }

    [Fact]
    public async Task An_old_yearly_payment_does_not_cover_the_new_plans_failed_renewal()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var yearly = await s.SubscribeAsync(owner, team, "chaox", "team", "yearly", seats: 5);
        s.Factory.Time.Advance(TimeSpan.FromDays(60));
        yearly.Status = "canceled"; // at once, in the Stripe Dashboard
        await s.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(yearly));

        var monthly = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 5);
        async Task<string> IncludedAsync() =>
            (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/usage")).GetProperty("pool").Str("includedUsd");
        (await IncludedAsync()).Should().Be("50.000000", "its first period is paid");
        (await RowAsync(s, team)).PaidThrough.Should().Be(monthly.PeriodEnd);

        s.Factory.Time.SetUtcNow(monthly.PeriodEnd.AddMinutes(5));
        s.Stripe.Renew(monthly);
        monthly.Status = "past_due";
        await s.SendEventAsync("invoice.payment_failed", BillingSetup.InvoiceObject(monthly));
        (await IncludedAsync()).Should().Be("0.000000", "nothing is included until the renewal is paid");
    }

    [Fact]
    public async Task Reading_invoices_is_limited_because_each_time_asks_Stripe()
    {
        await using var s = BillingSetup.Create();
        var (owner, team, _, _) = await TeamAsync(s, seats: 1);
        for (var i = 0; i < 60; i++)
            await owner.Client.GetJsonAsync($"/api/workspaces/{team}/billing/{(i % 2 == 0 ? "invoices" : "upcoming-invoice")}");
        (await owner.Client.GetAsync($"/api/workspaces/{team}/billing/invoices")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await owner.Client.GetAsync($"/api/workspaces/{team}/billing")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("""{"name": ["a list"]}""")]
    public async Task Only_an_unreadable_request_is_the_callers_fault(string body)
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner");
        await owner.MeAsync();
        var response = await owner.Client.PostAsync("/api/workspaces",
            new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json")));
        var problem = await ApiExtensions.ReadAsync(response, HttpStatusCode.BadRequest);
        problem.Code().Should().Be("invalid-request");
        problem.Str("detail").Should().NotContain("Command").And.NotContain("Request body\"");
    }

    [Fact]
    public async Task A_broken_maintenance_step_does_not_stop_the_others()
    {
        await using var factory = new AccountsApiFactory(configureServices: services =>
            services.AddScoped<IRequestHandler<PruneReservationsCommand, int>, BrokenPrune>());
        var worker = new MaintenanceWorker(factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new UsageOptions()), NullLogger<MaintenanceWorker>.Instance);
        worker.Name.Should().Be("maintenance");
        Ran.Clear();
        await factory.WithScopeAsync(async services =>
        {
            (await FluentActions.Awaiting(() => worker.RunStepsAsync(new Recording(services), default)).Should().ThrowAsync<AggregateException>())
                .Which.InnerExceptions.Should().ContainSingle().Which.Message.Should().Be("broken");
            return true;
        });
        Ran.Should().Equal("ExpireReservationsCommand", "PruneReservationsCommand", "PruneDeletedAccountUsagesCommand",
            "PruneWorkspaceActivityCommand", "PruneEndedInvitationsCommand", "RemindModeratorsCommand", "RemindOperatorsCommand", "PruneReportsCommand", "PruneProfileChangesCommand", "PruneExpiredConnectorsCommand");
    }

    private static readonly List<string> Ran = [];

    private sealed class BrokenPrune : IRequestHandler<PruneReservationsCommand, int>
    {
        public Task<int> Handle(PruneReservationsCommand request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("broken");
    }

    /// <summary>Records what goes through the mediator.</summary>
    private sealed class Recording(IServiceProvider inner) : IServiceProvider, IMediator
    {
        private IMediator Mediator => (IMediator)inner.GetService(typeof(IMediator))!;

        public object? GetService(Type serviceType) => serviceType == typeof(IMediator) ? this : inner.GetService(serviceType);

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Ran.Add(request.GetType().Name);
            return Mediator.Send(request, cancellationToken);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => throw new NotSupportedException();
    }
}
