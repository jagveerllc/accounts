using System.Net;
using Accounts.Application.Billing;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

public class AutomaticRefundTests
{
    [Fact]
    public async Task ASecondNotificationAfterDeletion_CannotRefundAnAlreadyCreditedPurchase()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var workspace = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var session = FakeStripe.SessionIdFrom((await owner.Client.PostJsonAsync($"/api/workspaces/{workspace}/billing/credit",
            new { pack = "credit_pack_10" }, HttpStatusCode.OK)).Str("url"));
        s.Stripe.CompletePaymentCheckout(session);
        var paid = new { id = session, @object = "checkout.session", mode = "payment" };
        (await s.SendEventAsync("checkout.session.async_payment_succeeded", paid)).Should().Be("credit-added");
        await owner.Client.DeleteAsync($"/api/workspaces/{workspace}", HttpStatusCode.NoContent);
        (await s.SendEventAsync("checkout.session.completed", paid)).Should().Be("already-credited");
        s.Stripe.CheckoutRefunds.Should().BeEmpty();
    }

    [Fact]
    public async Task ADeletedWorkspaceCredit_RefundsOnlyTheUnreturnedTaxInclusiveAmount_AndWaitsForFinality()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var workspace = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var session = FakeStripe.SessionIdFrom((await owner.Client.PostJsonAsync($"/api/workspaces/{workspace}/billing/credit",
            new { pack = "credit_pack_10" }, HttpStatusCode.OK)).Str("url"));
        var charge = s.Stripe.CompletePaymentCheckout(session) with { AmountCents = 1075 };
        s.Stripe.Charges[charge.Id] = charge;
        var checkout = s.Stripe.Sessions[session] with { AmountTotalCents = charge.AmountCents };
        await owner.Client.DeleteAsync($"/api/workspaces/{workspace}", HttpStatusCode.NoContent);

        const string eventId = "evt_delayed";
        var completed = new { id = session, @object = "checkout.session", mode = "payment" };
        async Task Retry()
        {
            var (payload, signature) = FakeStripe.Event(eventId, "checkout.session.completed", completed, s.Factory.Time);
            (await s.PostEventAsync(payload, signature)).IsSuccessStatusCode.Should().BeFalse();
        }
        var manual = new StripeRefund("re_manual", 200, "succeeded", null) { ChargeId = charge.Id, Currency = "usd" };
        var refunds = s.Stripe.Refunds[charge.PaymentIntentId!] = [manual];
        s.Stripe.Sessions[session] = checkout with { CustomerId = "cus_other" };
        await Retry();
        s.Stripe.Sessions[session] = checkout with { AmountTotalCents = null };
        await Retry();
        s.Stripe.Sessions[session] = checkout;
        refunds.Add(manual);
        await Retry();
        refunds[1] = manual with { Id = "re_other", Currency = "eur" };
        await Retry();
        refunds[1] = manual with { Id = "re_other", Status = "requires_action" };
        await Retry();
        s.Stripe.CheckoutRefunds.Should().BeEmpty();

        refunds[1] = refunds[1] with { Status = "failed" };
        var failed = new { id = "re_other", @object = "refund", charge = charge.Id };
        (await s.SendEventAsync("refund.failed", failed)).Should().Be("refund-review");
        s.Stripe.CreatedRefundStatus = "pending";
        await Retry();
        refunds.Last().AmountCents.Should().Be(875);
        s.Factory.Time.Advance(TimeSpan.FromHours(25));
        await Retry();
        refunds[^1] = refunds[^1] with { Status = "succeeded" };
        (await s.SendEventAsync("checkout.session.completed", completed, eventId)).Should().Be("refunded-deleted-workspace");
        (await s.SendEventAsync("checkout.session.completed", completed, eventId)).Should().Be("duplicate");
        s.Stripe.CheckoutRefunds.Should().ContainSingle();
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("requires_action")]
    [InlineData("failed")]
    public async Task AnUnconfirmedDuplicateRefund_RemainsRetryableUntilTheEntirePaymentIsReturned(string status)
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var first = await s.SubscribeAsync(owner, personal, "chaox", "pro");
        var started = await s.Stripe.CreateSubscriptionCheckoutAsync(new SubscriptionCheckout(first.Customer, personal,
            [new CheckoutLine("price_all_apps_pro_monthly", 1)], "https://x", "https://x", false, "dup", DateTime.UtcNow.AddHours(1)), default);
        var duplicate = s.Stripe.CompleteSubscriptionCheckout(started.Id);
        // Even a matching duplicate_subscription tag cannot prove the whole invoice was returned.
        var refunds = s.Stripe.Refunds[$"pi_{duplicate.Id}"] =
            [new StripeRefund("re_partial", 250, "succeeded", duplicate.Id) { ChargeId = $"ch_{duplicate.Id}", Currency = "usd" }];
        s.Stripe.CreatedRefundStatus = status;
        (await s.SendEventAsync("customer.subscription.created", BillingSetup.SubscriptionObject(duplicate))).Should().Be("duplicate-pending");
        refunds.Last().AmountCents.Should().Be(FakeStripe.LatestPaymentCents - 250);
        s.Factory.Time.Advance(TimeSpan.FromHours(1));
        (await s.RunAsync(new ResolveDuplicateSubscriptionsCommand())).Should().Be(0);
        var pending = await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>()
            .DuplicateSubscriptions.AsNoTracking().SingleAsync());
        pending.RefundedAt.Should().BeNull();
        pending.CanceledAt.Should().BeNull();
        duplicate.Status.Should().Be("active");
        if (status == "failed") s.Stripe.CreatedRefundStatus = "succeeded";
        else refunds[^1] = refunds[^1] with { Status = "succeeded" };
        s.Factory.Time.Advance(TimeSpan.FromHours(25));
        (await s.RunAsync(new ResolveDuplicateSubscriptionsCommand())).Should().Be(1);
        duplicate.Status.Should().Be("canceled");
        refunds.Where(r => r.Status == "succeeded").Sum(r => r.AmountCents).Should().Be(FakeStripe.LatestPaymentCents);
        s.Stripe.RefundedSubscriptions.Should().HaveCount(status == "failed" ? 2 : 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewInvoiceDuringRetry_CannotSettleTheOriginalRefund(bool cancellationFailed)
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var first = await s.SubscribeAsync(owner, personal, "chaox", "pro");
        var started = await s.Stripe.CreateSubscriptionCheckoutAsync(new SubscriptionCheckout(first.Customer, personal,
            [new CheckoutLine("price_all_apps_pro_monthly", 1)], "https://x", "https://x", false, "dup", DateTime.UtcNow.AddHours(1)), default);
        var duplicate = s.Stripe.CompleteSubscriptionCheckout(started.Id);
        if (cancellationFailed) s.Stripe.FailNextCancels = 1;
        else s.Stripe.FailNextRefunds = 1;
        (await s.SendEventAsync("customer.subscription.created", BillingSetup.SubscriptionObject(duplicate))).Should().Be("duplicate-pending");
        s.Factory.Time.SetUtcNow(duplicate.PeriodEnd.AddMinutes(1));
        s.Stripe.Renew(duplicate);
        (await s.RunAsync(new ResolveDuplicateSubscriptionsCommand())).Should().Be(0);
        s.Stripe.RefundedSubscriptions.Should().HaveCount(cancellationFailed ? 1 : 0);
        var pending = await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>()
            .DuplicateSubscriptions.AsNoTracking().SingleAsync());
        pending.IsResolved.Should().BeFalse();
        pending.CanceledAt.Should().BeNull();
    }
}
