using System.Net;
using Accounts.Application.Abstractions;
using Accounts.Application.Billing;
using Accounts.Application.Usage;
using Accounts.Infrastructure.Persistence;
using Accounts.Infrastructure.Stripe;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

public sealed class SubscriptionRefundTests
{
    private static object Notification => new { id = "ch_period", @object = "charge" };

    private sealed class InterruptedPeriods(IAccountsDbContext db, Func<bool> fail) : IUsagePeriodProvider
    {
        public Task<UsagePeriod> GetPeriodAsync(string workspaceId, DateTime at, CancellationToken cancellationToken) =>
            fail() ? throw new BillingProviderException("Ledger refresh interrupted.") :
                new BillingUsagePeriodProvider(db).GetPeriodAsync(workspaceId, at, cancellationToken);
    }

    [Fact]
    public async Task Retry_reconciles_the_ledger_after_an_interrupted_refund()
    {
        var interrupt = false;
        await using var setup = BillingSetup.Create(services: services =>
            services.AddScoped<IUsagePeriodProvider>(sp =>
                new InterruptedPeriods(sp.GetRequiredService<IAccountsDbContext>(), () => interrupt)));
        var owner = new TestUser(setup.Factory, "Interrupted");
        var id = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, id, "chaox", "pro");
        Refund(setup, subscription);
        interrupt = true;
        var (payload, signature) = FakeStripe.Event("evt_interrupted", "charge.refunded", Notification, setup.Factory.Time);
        (await setup.PostEventAsync(payload, signature)).IsSuccessStatusCode.Should().BeFalse();
        interrupt = false;
        (await setup.SendEventAsync("charge.refunded", Notification, "evt_interrupted")).Should().Be("already-refunded");
        var ledger = await setup.Factory.WithScopeAsync(sp =>
            sp.GetRequiredService<AccountsDbContext>().Ledgers.AsNoTracking().SingleAsync(l => l.WorkspaceId == id));
        ledger.IncludedCapMicros.Should().NotBeNull();
        (await setup.SendEventAsync("charge.refunded", Notification, "evt_interrupted")).Should().Be("duplicate");
    }

    [Fact]
    public void Provider_mapping_rejects_partial_payment_lists_and_proration_lines()
    {
        var invoice = new global::Stripe.Invoice
        {
            Id = "in_test", CustomerId = "cus_test", Status = "paid", BillingReason = "subscription_cycle",
            Total = 1000, AmountDue = 1000, AmountPaid = 1000, Currency = "usd",
            Parent = new() { SubscriptionDetails = new() { SubscriptionId = "sub_test" } },
            Payments = new()
            {
                Data =
                [
                    new()
                    {
                        Status = "paid", InvoiceId = "in_test", AmountPaid = 1000, Currency = "usd",
                        Payment = new() { PaymentIntentId = "pi_test" }
                    }
                ]
            }
        };
        var line = new global::Stripe.InvoiceLineItem
        {
            Amount = 1000, Quantity = 1, Currency = "usd",
            Period = new() { Start = DateTime.UnixEpoch, End = DateTime.UnixEpoch.AddMonths(1) },
            Parent = new() { SubscriptionItemDetails = new() { Subscription = "sub_test", SubscriptionItem = "si_test" } },
            Pricing = new() { PriceDetails = new() { PriceId = "price_test" } }
        };
        var payment = StripeBillingGateway.FullPayment(invoice, [line]);
        payment!.Lines.Single().ItemId.Should().Be("si_test");
        invoice.Payments.HasMore = true;
        StripeBillingGateway.FullPayment(invoice, [line]).Should().BeNull();
        invoice.Payments.HasMore = false;
        // On-demand usage of a period without any is a line of nothing.
        var unused = new global::Stripe.InvoiceLineItem
        {
            Amount = 0, Quantity = 0, Currency = "usd", Period = line.Period, Pricing = line.Pricing,
            Parent = new() { SubscriptionItemDetails = new() { Subscription = "sub_test", SubscriptionItem = "si_metered" } }
        };
        StripeBillingGateway.FullPayment(invoice, [line, unused])!.Lines.Should().ContainSingle();
        line.Parent.SubscriptionItemDetails.Proration = true;
        StripeBillingGateway.FullPayment(invoice, [line]).Should().BeNull();
    }

    private static StripeInvoice Refund(BillingSetup setup, FakeStripe.FakeSubscription subscription)
    {
        var lines = subscription.Items.Select(i => new PaidSubscriptionLine(i.Id, i.Price.Id, i.Quantity,
            subscription.PeriodStart, subscription.PeriodEnd)).ToArray();
        var amount = subscription.Items.Sum(i => i.Quantity * i.Price.UnitAmountCents!.Value);
        var invoice = new StripeInvoice($"in_{subscription.Id}", "paid", subscription.Id, [subscription.PeriodEnd],
            subscription.LatestInvoiceReason, [subscription.PeriodStart])
        {
            FullPayment = new PaidSubscriptionInvoice(subscription.Customer, "pi_period", "usd", amount, lines)
        };
        setup.Stripe.Invoices[invoice.Id] = invoice;
        setup.Stripe.Charges["ch_period"] = new StripeCharge("ch_period", amount, amount, "usd", "pi_period",
            new Dictionary<string, string>()) { VerifiedCustomerId = subscription.Customer };
        setup.Stripe.Refunds["pi_period"] =
        [
            new StripeRefund("re_first", 100, "succeeded", null) { ChargeId = "ch_period", Currency = "usd" },
            new StripeRefund("re_last", amount - 100, "succeeded", null) { ChargeId = "ch_period", Currency = "usd" }
        ];
        return invoice;
    }

    [Fact]
    public async Task Full_refund_survives_late_events_and_does_not_cancel_or_affect_next_period()
    {
        await using var setup = BillingSetup.Create();
        var owner = new TestUser(setup.Factory, "Refund");
        var id = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, id, "all-apps", "pro");
        var invoice = Refund(setup, subscription);
        async Task<string?> Tier() => BillingSetup.TierOf(
            await owner.Client.GetJsonAsync($"/api/workspaces/{id}/entitlements"), "chaox");
        (await Tier()).Should().Be("pro");
        (await setup.SendEventAsync("charge.refunded", Notification, "evt_full")).Should().Be("period-refunded");
        (await setup.SendEventAsync("charge.refunded", Notification, "evt_full")).Should().Be("duplicate");
        (await setup.SendEventAsync("refund.updated", new { id = "re_last", @object = "refund", charge = "ch_period" }))
            .Should().Be("already-refunded");
        await setup.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(subscription));
        await setup.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription));
        (await Tier()).Should().Be("free");
        subscription.Status.Should().Be("active");
        setup.Stripe.Updates.Should().BeEmpty();
        setup.Stripe.RefundedSubscriptions.Should().BeEmpty();
        setup.Factory.Time.Advance(new DateTimeOffset(subscription.PeriodEnd) - setup.Factory.Time.GetUtcNow());
        setup.Stripe.Renew(subscription);
        setup.Stripe.Invoices.TryRemove(invoice.Id, out _);
        await setup.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(subscription));
        (await Tier()).Should().Be("pro");
        setup.Stripe.Invoices[invoice.Id] = invoice;
        (await setup.SendEventAsync("charge.refunded", Notification)).Should().Be("refund-review");
        (await Tier()).Should().Be("pro");
    }

    /// <summary>A renewal's invoice also bills the last period's on-demand usage, on the metered item.</summary>
    [Fact]
    public async Task On_demand_usage_on_the_invoice_does_not_keep_the_plan_after_a_full_refund()
    {
        await using var setup = BillingSetup.Create();
        var owner = new TestUser(setup.Factory, "Metered");
        var id = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, id, "chaox", "pro");
        await owner.Client.PutJsonAsync($"/api/workspaces/{id}/billing/on-demand", new { enabled = true, spendLimitUsd = 5 }, HttpStatusCode.OK);
        var metered = subscription.Items.Single(i => i.Price.Metered);
        var invoice = Refund(setup, subscription);
        var paid = invoice.FullPayment!;
        setup.Stripe.Invoices[invoice.Id] = invoice with
        {
            FullPayment = paid with
            {
                Lines =
                [
                    .. paid.Lines.Where(l => l.ItemId != metered.Id),
                    new PaidSubscriptionLine(metered.Id, metered.Price.Id, 300, subscription.PeriodStart.AddMonths(-1), subscription.PeriodStart)
                ]
            }
        };

        (await setup.SendEventAsync("charge.refunded", Notification)).Should().Be("period-refunded");
        BillingSetup.TierOf(await owner.Client.GetJsonAsync($"/api/workspaces/{id}/entitlements"), "chaox").Should().Be("free");
    }

    [Fact]
    public async Task A_dispute_of_a_subscription_payment_is_left_to_a_person()
    {
        await using var setup = BillingSetup.Create();
        var owner = new TestUser(setup.Factory, "Dispute");
        var id = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, id, "chaox", "pro");
        setup.Stripe.Charges["ch_period"] = new StripeCharge("ch_period", 2000, 0, "usd", "pi_period", new Dictionary<string, string>())
        {
            CustomerId = subscription.Customer
        };
        setup.Stripe.Disputes["dp_period"] = new StripeDispute("dp_period", "ch_period", 2000, "needs_response");
        var dispute = new { id = "dp_period", @object = "dispute", charge = "ch_period" };

        (await setup.SendEventAsync("charge.dispute.created", dispute)).Should().Be("dispute-review");
        BillingSetup.TierOf(await owner.Client.GetJsonAsync($"/api/workspaces/{id}/entitlements"), "chaox").Should().Be("pro");
        setup.Stripe.Disputes["dp_period"] = setup.Stripe.Disputes["dp_period"] with { Status = "won" };
        (await setup.SendEventAsync("charge.dispute.closed", dispute)).Should().Be("ignored");
        setup.Stripe.Disputes["dp_period"] = setup.Stripe.Disputes["dp_period"] with { Status = "lost" };
        (await setup.SendEventAsync("charge.dispute.updated", dispute)).Should().Be("ignored", "the closing event tells of it once");
        (await setup.SendEventAsync("charge.dispute.closed", dispute)).Should().Be("dispute-lost");
        BillingSetup.TierOf(await owner.Client.GetJsonAsync($"/api/workspaces/{id}/entitlements"), "chaox").Should().Be("pro");
        setup.Stripe.Charges["ch_period"] = setup.Stripe.Charges["ch_period"] with { CustomerId = "cus_somebody" };
        (await setup.SendEventAsync("charge.dispute.created", dispute)).Should().Be("ignored");
    }

    [Fact]
    public async Task Mixed_instance_pending_replacement_is_untouched_and_unverified_refunds_never_remove_access()
    {
        await using var setup = BillingSetup.Create(new()
        {
            ["App:ProductLinks:poems:AppUrl"] = "https://poetry.example.com"
        }, extension: InstanceTests.Instances);
        var user = new TestUser(setup.Factory, "Poems");
        var id = (await user.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var sub = await setup.SubscribeAsync(user, id, "poems", "pro");
        await user.Client.ConfirmPlanAsync($"/api/workspaces/{id}/billing/changes",
            new { products = new[] { "poems", "arcade" }, interval = "monthly" }, HttpStatusCode.OK);
        await user.Client.ConfirmPlanAsync($"/api/workspaces/{id}/billing/changes",
            new { products = new[] { "arcade" }, interval = "monthly" }, HttpStatusCode.OK);
        var invoice = Refund(setup, sub);
        var payment = invoice.FullPayment!;
        var charge = setup.Stripe.Charges["ch_period"];
        using var service = setup.Factory.ClientFor(TestTokens.Service("poems-service"));
        async Task<bool> CanServe() => (await service.PostJsonAsync("/v1/entitlements/availability",
            new { product = "poems", workspaceIds = new[] { id } }, HttpStatusCode.OK))[0].GetProperty("canServe").GetBoolean();
        setup.Stripe.Charges[charge.Id] = charge with { AmountRefundedCents = 100 };
        (await setup.SendEventAsync("charge.refunded", Notification)).Should().Be("ignored");
        setup.Stripe.Charges[charge.Id] = charge;
        foreach (var other in new[]
                 {
                     invoice with { SubscriptionId = "sub_other" },
                     invoice with { BillingReason = "subscription_update" },
                     invoice with { FullPayment = payment with { CustomerId = "cus_other" } },
                     invoice with { FullPayment = payment with { PaymentIntentId = "pi_unrelated" } },
                     invoice with { FullPayment = payment with { Lines = [payment.Lines.First()] } },
                     invoice with { FullPayment = payment with { Lines = [payment.Lines.First(), payment.Lines.First()] } }
                 })
        {
            setup.Stripe.Invoices[invoice.Id] = other;
            (await setup.SendEventAsync("charge.refunded", Notification)).Should().Be("refund-review");
        }
        setup.Stripe.Invoices[invoice.Id] = invoice;
        var last = setup.Stripe.Refunds["pi_period"][1];
        setup.Stripe.Refunds["pi_period"][1] = last with { ChargeId = "ch_unrelated" };
        (await setup.SendEventAsync("charge.refunded", Notification)).Should().Be("refund-review");
        setup.Stripe.Refunds["pi_period"][1] = last with { Status = "pending" };
        var (payload, signature) = FakeStripe.Event("evt_retry", "charge.refunded", Notification, setup.Factory.Time);
        (await setup.PostEventAsync(payload, signature)).IsSuccessStatusCode.Should().BeFalse();
        (await CanServe()).Should().BeTrue();
        setup.Stripe.Refunds["pi_period"][1] = last;
        (await setup.SendEventAsync("charge.refunded", Notification, "evt_retry")).Should().Be("period-refunded");
        var billing = await setup.Factory.WithScopeAsync(sp =>
            sp.GetRequiredService<AccountsDbContext>().WorkspaceBillings.AsNoTracking().SingleAsync(b => b.WorkspaceId == id));
        billing.PeriodRefunded().Should().BeTrue();
        billing.PendingItems!.Single().Item.Should().Be("arcade_monthly");
        billing.Items.Should().HaveCount(2);
        billing.CancelAtPeriodEnd.Should().BeFalse();
        billing.StripeSubscriptionId.Should().Be(sub.Id);
        (await CanServe()).Should().BeFalse();
    }
}
