using System.Net;
using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Billing;
using Accounts.Application.ClaimSync;
using Accounts.Domain.Billing;
using Accounts.Domain.ClaimSync;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Accounts.Tests.Api;

/// <summary>
/// Billing cases from the accounts#5 review: prorated included usage, pending changes when Stripe renews first,
/// seats, duplicate subscriptions, interval switches, past due, the customer mapping, credit reversals, Admin seat
/// limits, catalog changes and 3D Secure.
/// </summary>
public class BillingReviewTests
{
    private static Task<JsonElement> EntitlementsAsync(TestUser user, string workspace) =>
        user.Client.GetJsonAsync($"/api/workspaces/{workspace}/entitlements");

    private static async Task<JsonElement> PoolAsync(TestUser user, string workspace) =>
        (await user.Client.GetJsonAsync($"/api/workspaces/{workspace}/usage")).GetProperty("pool");

    private static async Task<string> PersonalAsync(TestUser user) => (await user.MeAsync()).GetProperty("workspaces")[0].Str("id");

    private static object Usage(string workspace, TestUser user, decimal seconds, string key) => new
    {
        workspaceId = workspace, product = "chaox", accountSub = user.Sub, meter = "cloud_cpu_seconds", quantity = seconds, idempotencyKey = key
    };

    private static object Plan(int seats, params string[] products) => new { products, interval = "monthly", seats };

    [Fact]
    public async Task ALateIncrease_IsGrantedProrated_AndRaisingAndLoweringCantMintUsage()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 1);
        (await PoolAsync(owner, team)).Str("includedUsd").Should().Be("10.000000");
        var changes = $"/api/workspaces/{team}/billing/changes";

        // 99 more seats 50 minutes before renewal: Stripe charges about 1.1 USD for them, and 1.1 USD of usage comes with them.
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(-50));
        await owner.Client.ConfirmPlanAsync(changes, Plan(100, "chaox"), HttpStatusCode.OK);
        var included = decimal.Parse((await PoolAsync(owner, team)).Str("includedUsd"), System.Globalization.CultureInfo.InvariantCulture);
        included.Should().BeInRange(11.10m, 11.12m);
        (await EntitlementsAsync(owner, team)).Str("includedUsageUsd").Should().Be("1000.000000", "the plan's whole-period amount");

        // Straight back down (applied at once, inside the lead time) and up again: nothing more.
        await owner.Client.ConfirmPlanAsync(changes, Plan(1, "chaox"), HttpStatusCode.OK);
        (await s.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);
        subscription.Items.Single().Quantity.Should().Be(1, "Stripe renews with one seat");
        s.Factory.Time.Advance(TimeSpan.FromSeconds(1)); // each request has its own time, so its own idempotency key
        await owner.Client.ConfirmPlanAsync(changes, Plan(100, "chaox"), HttpStatusCode.OK);
        await owner.Client.ConfirmPlanAsync(changes, Plan(1, "chaox"), HttpStatusCode.OK);
        (await s.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);

        // 990 USD of usage: about 11.1 USD from included usage, the rest past the pool.
        var chaox = s.Factory.ClientFor(TestTokens.Service("chaox-service"));
        await chaox.UseAsync(Usage(team, owner, 19_800_000m, "big"));
        var pool = await PoolAsync(owner, team);
        pool.Str("includedUsd").Should().Be(included.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture));
        decimal.Parse(pool.Str("onDemandUsd"), System.Globalization.CultureInfo.InvariantCulture).Should().BeGreaterThan(978m);
    }

    [Fact]
    public async Task AddingAProductOrAllApps_IsProratedToo()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        var subscription = await s.SubscribeAsync(ada, personal, "chaox", "pro");
        (await PoolAsync(ada, personal)).Str("includedUsd").Should().Be("15.000000");

        // All Apps (25 USD) with half of the 31-day period left: 7.5 USD more.
        s.Factory.Time.SetUtcNow(subscription.PeriodStart + (subscription.PeriodEnd - subscription.PeriodStart) / 2);
        await ada.Client.ConfirmPlanAsync($"/api/workspaces/{personal}/billing/changes",
            new { products = new[] { "all-apps" }, interval = "monthly" }, HttpStatusCode.OK);
        (await PoolAsync(ada, personal)).Str("includedUsd").Should().Be("22.500000");

        // At renewal the whole All Apps amount.
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(1));
        s.Stripe.Renew(subscription);
        await s.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription));
        (await PoolAsync(ada, personal)).Str("includedUsd").Should().Be("30.000000");
    }

    [Fact]
    public async Task APendingDecrease_IsAppliedAtOnce_WhenStripeRenewedFirst()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 3);
        await owner.Client.ConfirmPlanAsync($"/api/workspaces/{team}/billing/changes", Plan(1, "chaox"), HttpStatusCode.OK);

        // The worker didn't run in the last hour; Stripe renews with 3 seats and its webhook arrives first.
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(5));
        s.Stripe.Renew(subscription);
        (await s.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        (await s.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1, "the change was due at the old period end");

        s.Stripe.Updates.Last().Update.ProrationBehavior.Should().Be("create_prorations", "the overcharge is credited");
        subscription.Items.Single().Quantity.Should().Be(1);
        (await EntitlementsAsync(owner, team)).GetProperty("seats").GetProperty("limit").GetInt32().Should().Be(1);
        (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/billing")).GetProperty("subscription").GetProperty("pending")
            .ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Seats_NobodyJoinsBeyondPaidSeats_AndSeatsAreRaisedAtRenewal()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 5);
        await owner.Client.ConfirmPlanAsync($"/api/workspaces/{team}/billing/changes", Plan(1, "chaox"), HttpStatusCode.OK);
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(-30));
        (await s.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);

        // Retained until the end: products and included usage, but not seats.
        var bob = new TestUser(s.Factory, "Bob");
        (await owner.InviteAsync(team, bob.Email, "member", HttpStatusCode.Conflict)).Code().Should().Be("seat-limit");

        // Stripe renews with one seat; then two members get in by a path that skipped the seat check.
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(1));
        s.Stripe.Renew(subscription);
        await s.Factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var workspace = await db.Workspaces.Include(w => w.Members).SingleAsync(w => w.Id == team);
            foreach (var name in new[] { "Carol", "Dave" })
            {
                var user = new TestUser(s.Factory, name);
                await user.MeAsync();
                var account = await db.Accounts.SingleAsync(a => a.Sub == user.Sub);
                workspace.AddMember(account, Accounts.Domain.Workspaces.WorkspaceRole.Member,
                    Accounts.Domain.Workspaces.MembershipCaps.None, DateTime.UtcNow);
            }
            await db.SaveChangesAsync();
        });
        await s.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription));

        // Just after the renewal: raised at once, prorated, and logged.
        (await s.RunAsync(new EnforcePaidSeatsCommand())).Should().Be(1);
        subscription.Items.Single().Quantity.Should().Be(3);
        s.Stripe.Updates.Last().Update.ProrationBehavior.Should().Be("always_invoice");
        (await s.RunAsync(new EnforcePaidSeatsCommand())).Should().Be(0);

        // Mid-period, nothing happens until the next renewal approaches.
        subscription.Items[0] = subscription.Items[0] with { Quantity = 2 };
        await s.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription));
        s.Factory.Time.SetUtcNow(subscription.PeriodStart.AddDays(10));
        (await s.RunAsync(new EnforcePaidSeatsCommand())).Should().Be(0);
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(-30));
        (await s.RunAsync(new EnforcePaidSeatsCommand())).Should().Be(1);
        subscription.Items.Single().Quantity.Should().Be(3);
        s.Stripe.Updates.Last().Update.ProrationBehavior.Should().Be("none", "the renewal invoice charges it");
    }

    [Fact]
    public async Task Checkout_RequiresCurrentTermsAfterActivation_EvenForALegacyPlan()
    {
        await using var s = BillingSetup.Create();
        var user = new TestUser(s.Factory, "Buyer");
        var url = $"/api/workspaces/{await PersonalAsync(user)}/billing/checkout";
        var pricing = await user.Client.GetJsonAsync("/api/billing/pricing");
        var revision = pricing.Str("catalogRevision");
        var legacy = new { product = "chaox", tier = "pro", interval = "monthly" };
        var stale = new { legacy.product, legacy.tier, legacy.interval, catalogRevision = "stale" };
        (await user.Client.PostJsonAsync(url, stale, HttpStatusCode.Conflict)).Code().Should().Be("stale-catalog");
        s.Factory.Services.GetRequiredService<CatalogRuntime>().Activate(revision, new("test", null, new()));
        foreach (var request in new object[] { stale, legacy, new { lookupKey = "chaox_pro_monthly" },
                     new { lookupKey = "chaox_pro_monthly", catalogRevision = "previous" } })
            (await user.Client.PostJsonAsync(url, request, HttpStatusCode.Conflict)).Code().Should().Be("stale-catalog");
        s.Stripe.SubscriptionCheckouts.Should().BeEmpty();
    }

    [Fact]
    public async Task Checkout_ReusesOrReplacesTheOpenSession_SoTwoCantBothBePaid()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        var url = $"/api/workspaces/{personal}/billing/checkout";

        var first = (await ada.Client.PostJsonAsync(url, new { product = "chaox", tier = "pro", interval = "monthly" }, HttpStatusCode.OK)).Str("url");
        (await ada.Client.PostJsonAsync(url, new { product = "chaox", tier = "pro", interval = "monthly" }, HttpStatusCode.OK)).Str("url")
            .Should().Be(first, "the same request reuses the open session");
        s.Stripe.SessionExpiry.Values.Single().Should().Be(s.Factory.Time.GetUtcNow().UtcDateTime.AddMinutes(32),
            "the next whole minute plus 31 minutes");

        s.Factory.Time.Advance(TimeSpan.FromMinutes(2));
        var second = (await ada.Client.PostJsonAsync(url, new { product = "all-apps", tier = "pro", interval = "monthly" }, HttpStatusCode.OK)).Str("url");
        second.Should().NotBe(first);
        s.Stripe.ExpiredSessions.Should().Equal(FakeStripe.SessionIdFrom(first));
        FluentActions.Invoking(() => s.Stripe.CompleteSubscriptionCheckout(FakeStripe.SessionIdFrom(first)))
            .Should().Throw<InvalidOperationException>("an expired session can't be paid");

        // The open session was paid but its webhook hasn't arrived: a different checkout is refused.
        s.Stripe.CompleteSubscriptionCheckout(FakeStripe.SessionIdFrom(second));
        // A delayed completion event remains possible beyond the locally cached expiration.
        s.Factory.Time.Advance(TimeSpan.FromMinutes(45));
        (await ada.Client.PostJsonAsync(url, new { product = "chaox", tier = "pro", interval = "yearly" }, HttpStatusCode.Conflict))
            .Code().Should().Be("checkout-completed");
    }

    [Fact]
    public async Task ADuplicateSubscription_IsCancelledAndRefunded_WithANotice()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        var first = await s.SubscribeAsync(ada, personal, "chaox", "pro");

        // A second subscription for the same customer (a session created outside the account center).
        var started = await s.Stripe.CreateSubscriptionCheckoutAsync(new SubscriptionCheckout(first.Customer, personal,
            [new CheckoutLine("price_all_apps_pro_monthly", 1)], "https://x", "https://x", false, "dup", DateTime.UtcNow.AddHours(1)), default);
        var duplicate = s.Stripe.CompleteSubscriptionCheckout(started.Id);
        (await s.SendEventAsync("customer.subscription.created", BillingSetup.SubscriptionObject(duplicate))).Should().Be("duplicate-cancelled");

        duplicate.Status.Should().Be("canceled");
        s.Stripe.RefundedSubscriptions.Should().Equal(duplicate.Id);
        var billing = await ada.Client.GetJsonAsync($"/api/workspaces/{personal}/billing");
        billing.GetProperty("subscription").GetProperty("plan").Str("label").Should().Be("Pro · Chaox · Monthly");
        var notice = billing.GetProperty("duplicateSubscription");
        notice.Str("subscriptionId").Should().Be(duplicate.Id);
        notice.Str("status").Should().Be("cancelled");
        notice.GetProperty("refunded").GetBoolean().Should().BeTrue();
        notice.GetProperty("detectedAt").ValueKind.Should().Be(JsonValueKind.String);
        notice.GetProperty("canceledAt").ValueKind.Should().Be(JsonValueKind.String);

        // Its later events are stale.
        (await s.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(duplicate))).Should().Be("stale-subscription");
    }

    [Fact]
    public async Task ASubscriptionBelongsToOneWorkspace()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        await s.SubscribeAsync(ada, personal, "chaox", "pro");
        var bob = new TestUser(s.Factory, "Bob");
        var bobs = await PersonalAsync(bob);
        var subscriptionId = s.Stripe.Subscriptions.Keys.Single();

        await s.Factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var other = WorkspaceBilling.Create(bobs);
            other.ApplySubscription(new SubscriptionState(subscriptionId, "cus_other", SubscriptionStatus.Active, BillingInterval.Monthly,
                [], null, null, null, false), DateTime.UtcNow, TimeSpan.FromDays(7));
            db.WorkspaceBillings.Add(other);
            await db.Invoking(d => d.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>("StripeSubscriptionId is unique");
        });
    }

    [Fact]
    public async Task TheStoredCustomerMapping_WinsOverAMetadataHint()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var adas = await PersonalAsync(ada);
        var subscription = await s.SubscribeAsync(ada, adas, "chaox", "pro");
        var bob = new TestUser(s.Factory, "Bob");
        var bobs = await PersonalAsync(bob);

        // An event whose metadata names Bob's workspace: Ada's stored customer decides.
        subscription.Metadata["workspace_id"] = bobs;
        (await s.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        BillingSetup.TierOf(await EntitlementsAsync(bob, bobs), "chaox").Should().Be("free");

        // A workspace without a customer never takes a subscription from a hint alone.
        var foreign = new FakeStripe.FakeSubscription { Id = "sub_foreign", Customer = "cus_foreign", PeriodStart = DateTime.UtcNow, PeriodEnd = DateTime.UtcNow.AddMonths(1) };
        foreign.Items.Add(new StripeSubscriptionItem("si_f", s.Stripe.Prices["chaox_pro_monthly"], 1, null, null));
        foreign.Metadata["workspace_id"] = bobs;
        s.Stripe.Subscriptions[foreign.Id] = foreign;
        (await s.SendEventAsync("customer.subscription.created", BillingSetup.SubscriptionObject(foreign))).Should().Be("unknown-customer");
        BillingSetup.TierOf(await EntitlementsAsync(bob, bobs), "chaox").Should().Be("free");
    }

    [Fact]
    public async Task YearlyToMonthly_KeepsTheYearlyPeriodUntilItEnds_ThenFollowsStripesNewAnchor()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        var subscription = await s.SubscribeAsync(ada, personal, "chaox", "pro", "yearly");
        var yearStart = subscription.PeriodStart;
        var yearEnd = subscription.PeriodEnd;
        (await PoolAsync(ada, personal)).Str("includedUsd").Should().Be("125.000000");

        var pending = await ada.Client.ConfirmPlanAsync($"/api/workspaces/{personal}/billing/changes",
            new { products = new[] { "chaox" }, interval = "monthly" }, HttpStatusCode.OK);
        pending.GetProperty("subscription").GetProperty("pending").Str("interval").Should().Be("monthly");

        // Applied an hour early: Stripe moves the anchor and starts a monthly period now; usage stays in the year.
        var appliedAt = yearEnd.AddMinutes(-30);
        s.Factory.Time.SetUtcNow(appliedAt);
        (await s.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);
        subscription.PeriodStart.Should().Be(appliedAt);
        var during = await ada.Client.GetJsonAsync($"/api/workspaces/{personal}/usage");
        during.GetProperty("periodStart").GetDateTime().Should().Be(yearStart);
        during.GetProperty("periodEnd").GetDateTime().Should().Be(yearEnd);
        during.GetProperty("pool").Str("includedUsd").Should().Be("125.000000", "no rollover while the yearly item is kept");

        s.Factory.Time.SetUtcNow(yearEnd.AddMinutes(1));
        var after = await ada.Client.GetJsonAsync($"/api/workspaces/{personal}/usage");
        after.GetProperty("periodStart").GetDateTime().Should().Be(yearEnd, "the year ran to its end; then Stripe's monthly period");
        after.GetProperty("periodEnd").GetDateTime().Should().Be(appliedAt.AddMonths(1));
        after.GetProperty("pool").Str("includedUsd").Should().Be("15.000000");
        after.GetProperty("pool").Str("includedUsedUsd").Should().Be("0.000000", "a period that ran to its end carries nothing");
    }

    /// <summary>
    /// The worker's early Yearly-to-Monthly switch starts a monthly period now; its first invoice is an update's
    /// (<c>subscription_update</c>), not a renewal. Once paid, the new period is paid, so plan changes go on.
    /// </summary>
    [Fact]
    public async Task YearlyToMonthly_AppliedByTheWorker_ThePaidSwitchInvoicePaysTheNewPeriod()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        var subscription = await s.SubscribeAsync(ada, personal, "chaox", "pro", "yearly");
        await ada.Client.ConfirmPlanAsync($"/api/workspaces/{personal}/billing/changes",
            new { products = new[] { "chaox" }, interval = "monthly" }, HttpStatusCode.OK);
        var addArxtic = new { products = new[] { "chaox", "arxtic" }, interval = "monthly" };

        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(-30));
        (await s.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);
        subscription.LatestInvoiceReason.Should().Be("subscription_update");
        s.Factory.Time.Advance(TimeSpan.FromHours(1)); // past the yearly period's end
        (await ada.Client.PostJsonAsync($"/api/workspaces/{personal}/billing/changes/preview", addArxtic, HttpStatusCode.OK))
            .Str("when").Should().Be("now");

        // The same switch, with the invoice paid only later: invoice.paid says so.
        await using var t = BillingSetup.Create();
        var bob = new TestUser(t.Factory, "Bob");
        var bobs = await PersonalAsync(bob);
        var yearly = await t.SubscribeAsync(bob, bobs, "chaox", "pro", "yearly");
        await bob.Client.ConfirmPlanAsync($"/api/workspaces/{bobs}/billing/changes",
            new { products = new[] { "chaox" }, interval = "monthly" }, HttpStatusCode.OK);
        t.Factory.Time.SetUtcNow(yearly.PeriodEnd.AddMinutes(-30));
        t.Stripe.Invoices[$"in_{yearly.Id}"] = new StripeInvoice($"in_{yearly.Id}", "open", yearly.Id, [yearly.PeriodEnd]);
        (await t.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);
        t.Factory.Time.Advance(TimeSpan.FromHours(1));
        t.Stripe.Invoices[$"in_{yearly.Id}"] = new StripeInvoice($"in_{yearly.Id}", "open", yearly.Id, [yearly.PeriodEnd],
            "subscription_update", [yearly.PeriodStart]);
        (await bob.Client.PostJsonAsync($"/api/workspaces/{bobs}/billing/changes/preview", addArxtic, HttpStatusCode.Conflict))
            .Code().Should().Be("period-unpaid");
        t.Stripe.Invoices[$"in_{yearly.Id}"] = new StripeInvoice($"in_{yearly.Id}", "paid", yearly.Id, [yearly.PeriodEnd],
            "subscription_update", [yearly.PeriodStart]);
        (await t.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(yearly))).Should().Be("applied");
        t.Stripe.Invoices[$"in_{yearly.Id}"] = new StripeInvoice($"in_{yearly.Id}", "open", yearly.Id, [yearly.PeriodEnd]);
        (await bob.Client.PostJsonAsync($"/api/workspaces/{bobs}/billing/changes/preview", addArxtic, HttpStatusCode.OK))
            .Str("when").Should().Be("now");
    }

    [Fact]
    public async Task PastDueAtRenewal_KeepsFeatures_WithholdsTheNewPeriodsUsageAndOnDemand_UntilPaid()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 2);
        (await owner.Client.PutAsync($"/api/workspaces/{team}/billing/on-demand",
            System.Net.Http.Json.JsonContent.Create(new { enabled = true, spendLimitUsd = 1000 }))).StatusCode.Should().Be(HttpStatusCode.OK);
        var chaox = s.Factory.ClientFor(TestTokens.Service("chaox-service"));

        // The renewal fails.
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(5));
        s.Stripe.Renew(subscription);
        subscription.Status = "past_due";
        (await s.SendEventAsync("invoice.payment_failed", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");

        BillingSetup.TierOf(await EntitlementsAsync(owner, team), "chaox").Should().Be("team", "features and limits stay");
        var pool = await PoolAsync(owner, team);
        pool.Str("includedUsd").Should().Be("0.000000", "the unpaid period's included usage waits");
        pool.GetProperty("spendLimitUsd").ValueKind.Should().Be(JsonValueKind.Null, "no on-demand usage while past due");
        (await chaox.PostJsonAsync("/v1/usage/reservations", Usage(team, owner, 100, "r1"), HttpStatusCode.PaymentRequired)).Code().Should().Be("usage-limit");

        // Credit stays usable.
        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/dev/credit", new { amountUsd = 1 }, HttpStatusCode.OK);
        await chaox.PostJsonAsync("/v1/usage/reservations", Usage(team, owner, 100, "r2"), HttpStatusCode.Created);

        // Paid ten days later: the whole period's included usage, not prorated, and on-demand again.
        s.Factory.Time.Advance(TimeSpan.FromDays(10));
        subscription.Status = "active";
        (await s.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");
        var paid = await PoolAsync(owner, team);
        paid.Str("includedUsd").Should().Be("20.000000");
        paid.Str("spendLimitUsd").Should().Be("1000.000000");
    }

    [Fact]
    public async Task RefundedOrDisputedCredit_IsTakenBack_EvenBelowZero()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        await s.SubscribeAsync(ada, personal, "chaox", "pro");
        var checkout = await ada.Client.PostJsonAsync($"/api/workspaces/{personal}/billing/credit", new { pack = "credit_pack_50" }, HttpStatusCode.OK);
        var sessionId = FakeStripe.SessionIdFrom(checkout.Str("url"));
        var charge = s.Stripe.CompletePaymentCheckout(sessionId);
        await s.SendEventAsync("checkout.session.completed", new { id = sessionId, @object = "checkout.session", mode = "payment" });
        var chaox = s.Factory.ClientFor(TestTokens.Service("chaox-service"));
        // 45 USD: 15 USD of included usage, then 30 USD of the credit.
        await chaox.UseAsync(Usage(personal, ada, 900_000, "spend"));
        (await PoolAsync(ada, personal)).Str("creditUsd").Should().Be("20.000000");

        // A partial refund of 20 USD takes back 20 USD of credit.
        s.Stripe.Charges[charge.Id] = charge with { AmountRefundedCents = 2000 };
        var refunded = new { id = charge.Id, @object = "charge", customer = "cus_x" };
        (await s.SendEventAsync("charge.refunded", refunded, "evt_refund")).Should().Be("credit-reversed");
        (await s.SendEventAsync("charge.refunded", refunded, "evt_refund")).Should().Be("duplicate");
        (await PoolAsync(ada, personal)).Str("creditUsd").Should().Be("0.000000");

        // A dispute of the whole payment takes back the rest: the balance goes negative and blocks new usage.
        s.Stripe.Disputes["dp_1"] = new StripeDispute("dp_1", charge.Id, 5000, "needs_response");
        (await s.SendEventAsync("charge.dispute.created", new { id = "dp_1", @object = "dispute", charge = charge.Id })).Should().Be("credit-reversed");
        (await PoolAsync(ada, personal)).Str("creditUsd").Should().Be("-30.000000");
        (await chaox.PostJsonAsync("/v1/usage/reservations", Usage(personal, ada, 10, "blocked"), HttpStatusCode.PaymentRequired))
            .Code().Should().Be("usage-limit");

        // Its amount changes while it is open. Evidence that is sent changes nothing.
        var updated = new { id = "dp_1", @object = "dispute", charge = charge.Id };
        s.Stripe.Disputes["dp_1"] = new StripeDispute("dp_1", charge.Id, 3000, "under_review");
        (await s.SendEventAsync("charge.dispute.updated", updated)).Should().Be("credit-restored");
        (await PoolAsync(ada, personal)).Str("creditUsd").Should().Be("-10.000000");
        (await s.SendEventAsync("charge.dispute.updated", updated)).Should().Be("nothing-to-reverse");

        // The merchant wins the dispute: what it took is back; what the refund took stays taken.
        s.Stripe.Disputes["dp_1"] = new StripeDispute("dp_1", charge.Id, 5000, "won");
        var closed = new { id = "dp_1", @object = "dispute", charge = charge.Id };
        (await s.SendEventAsync("charge.dispute.funds_reinstated", closed)).Should().Be("credit-restored", "it may come before the closing one");
        (await s.SendEventAsync("charge.dispute.closed", closed, "evt_won")).Should().Be("nothing-to-reverse");
        (await s.SendEventAsync("charge.dispute.closed", closed, "evt_won")).Should().Be("duplicate");
        (await PoolAsync(ada, personal)).Str("creditUsd").Should().Be("0.000000");
        (await s.SendEventAsync("charge.dispute.created", new { id = "dp_1", @object = "dispute", charge = charge.Id }, "evt_late"))
            .Should().Be("nothing-to-reverse", "a late created event reads the dispute as won");

        // A second dispute is lost: the credit goes again.
        s.Stripe.Disputes["dp_2"] = new StripeDispute("dp_2", charge.Id, 5000, "lost");
        (await s.SendEventAsync("charge.dispute.closed", new { id = "dp_2", @object = "dispute", charge = charge.Id })).Should().Be("credit-reversed");
        (await PoolAsync(ada, personal)).Str("creditUsd").Should().Be("-30.000000");

        // A refund after the dispute adds nothing more; subscription payments aren't credit.
        s.Stripe.Charges[charge.Id] = charge with { AmountRefundedCents = 5000 };
        (await s.SendEventAsync("charge.refunded", refunded)).Should().Be("nothing-to-reverse");
        s.Stripe.Charges["ch_subscription"] = new StripeCharge("ch_subscription", 2000, 2000, "usd", "pi_s", new Dictionary<string, string>());
        (await s.SendEventAsync("charge.refunded", new { id = "ch_subscription", @object = "charge" })).Should().Be("ignored");
    }

    private sealed class ReviewLog : ILogger<HandleStripeEventCommandHandler>
    {
        public List<long> Amounts { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Error || eventId != LogEvents.CorrectByHand || state is not IEnumerable<KeyValuePair<string, object?>> fields)
                return;
            foreach (var (key, value) in fields)
                if (key == "ReviewCents" && value is long cents)
                    Amounts.Add(cents);
        }
    }

    [Fact]
    public async Task PartialDisputes_ReconcileTheEntireCharge_RegardlessOfDeliveryOrder()
    {
        var review = new ReviewLog();
        await using var s = BillingSetup.Create(services: services =>
            services.AddSingleton<ILogger<HandleStripeEventCommandHandler>>(review));
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        await s.SubscribeAsync(ada, personal, "chaox", "pro");
        var checkout = await ada.Client.PostJsonAsync($"/api/workspaces/{personal}/billing/credit",
            new { pack = "credit_pack_50" }, HttpStatusCode.OK);
        var sessionId = FakeStripe.SessionIdFrom(checkout.Str("url"));
        var charge = s.Stripe.CompletePaymentCheckout(sessionId);
        await s.SendEventAsync("checkout.session.completed", new { id = sessionId, @object = "checkout.session", mode = "payment" });

        var first = new { id = "dp_first", @object = "dispute", charge = charge.Id };
        var second = new { id = "dp_second", @object = "dispute", charge = charge.Id };
        s.Stripe.Disputes[first.id] = new StripeDispute(first.id, charge.Id, 1000, "under_review");
        s.Stripe.Disputes[second.id] = new StripeDispute(second.id, charge.Id, 1500, "lost");
        s.Stripe.Disputes["dp_other"] = new StripeDispute("dp_other", "ch_other", 5000, "lost");
        s.Stripe.Disputes["dp_prevented"] = new StripeDispute("dp_prevented", charge.Id, 5000, "prevented");

        // The first delivered webhook already sees both disputes on this charge.
        (await s.SendEventAsync("charge.dispute.closed", second)).Should().Be("credit-reversed");
        (await PoolAsync(ada, personal)).Str("creditUsd").Should().Be("25.000000");
        (await s.SendEventAsync("charge.dispute.created", first)).Should().Be("nothing-to-reverse");

        // A partial refund might overlap. Never take the same credit twice.
        s.Stripe.Charges[charge.Id] = charge with { AmountRefundedCents = 500 };
        var refunded = new { id = charge.Id, @object = "charge" };
        review.Amounts.Should().BeEmpty();
        (await s.SendEventAsync("charge.refunded", refunded, "evt_refund")).Should().Be("nothing-to-reverse");
        (await s.SendEventAsync("charge.refunded", refunded, "evt_refund")).Should().Be("duplicate");
        review.Amounts.Should().Equal(500L);
        var stored = await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>()
            .ProcessedStripeEvents.SingleAsync(e => e.EventId == "evt_refund"));
        stored.ReviewChargeId.Should().Be(charge.Id);
        stored.ReviewCents.Should().Be(500);
        stored.ReviewedAt.Should().BeNull();
        (await s.SendEventAsync("charge.dispute.updated", first)).Should().Be("nothing-to-reverse");
        review.Amounts.Should().Equal([500L], "more evidence is nothing to look at again");
        s.Stripe.Disputes[first.id] = s.Stripe.Disputes[first.id] with { Status = "won" };
        (await s.SendEventAsync("charge.dispute.closed", first, "evt_won")).Should().Be("credit-restored");
        (await s.SendEventAsync("charge.dispute.closed", first, "evt_won")).Should().Be("duplicate");
        (await s.SendEventAsync("charge.dispute.created", first)).Should().Be("nothing-to-reverse");
        (await PoolAsync(ada, personal)).Str("creditUsd").Should().Be("35.000000");

        // The refund is now larger. At most $10 more could be due on the $50 purchase.
        s.Stripe.Charges[charge.Id] = charge with { AmountRefundedCents = 4000 };
        (await s.SendEventAsync("charge.refunded", refunded)).Should().Be("credit-reversed");
        (await PoolAsync(ada, personal)).Str("creditUsd").Should().Be("10.000000");
        review.Amounts.Last().Should().Be(1000L);
        var warnings = review.Amounts.Count;

        // Even a set of disputes larger than the charge can only reverse the original credit.
        s.Stripe.Disputes["dp_third"] = new StripeDispute("dp_third", charge.Id, 4000, "needs_response");
        (await s.SendEventAsync("charge.dispute.created", new { id = "dp_third", @object = "dispute", charge = charge.Id }))
            .Should().Be("credit-reversed");
        (await PoolAsync(ada, personal)).Str("creditUsd").Should().Be("0.000000");
        review.Amounts.Should().HaveCount(warnings, "the full purchase was already reversed");
    }

    [Fact]
    public async Task Admins_AddAtMost25SeatsAtATime_UpTo100()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var admin = new TestUser(s.Factory, "Admin");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, admin, "admin");
        await s.SubscribeAsync(owner, team, "chaox", "team", seats: 2);
        var changes = $"/api/workspaces/{team}/billing/changes";

        (await admin.Client.PostJsonAsync(changes, Plan(28, "chaox"), HttpStatusCode.Forbidden)).Code().Should().Be("owner-only");
        await admin.Client.ConfirmPlanAsync(changes, Plan(27, "chaox"), HttpStatusCode.OK);
        await admin.Client.ConfirmPlanAsync(changes, Plan(52, "chaox"), HttpStatusCode.OK);
        await admin.Client.ConfirmPlanAsync(changes, Plan(77, "chaox"), HttpStatusCode.OK);
        await admin.Client.ConfirmPlanAsync(changes, Plan(100, "chaox"), HttpStatusCode.OK);
        (await admin.Client.PostJsonAsync(changes, Plan(101, "chaox"), HttpStatusCode.Forbidden)).Code().Should().Be("owner-only");
        await owner.Client.ConfirmPlanAsync(changes, Plan(150, "chaox"), HttpStatusCode.OK);
    }

    [Fact]
    public async Task AnUpgradeNeedingAuthentication_SaysSo_AndChangesNothing()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        await s.SubscribeAsync(ada, personal, "chaox", "pro");

        s.Stripe.RequireAuthenticationNextUpdate = true;
        var problem = await ada.Client.ConfirmPlanAsync($"/api/workspaces/{personal}/billing/changes",
            new { products = new[] { "all-apps" }, interval = "monthly" }, HttpStatusCode.PaymentRequired);
        problem.Code().Should().Be("payment-authentication-required");
        problem.Str("detail").Should().Contain("3D Secure").And.Contain("Nothing changed");
        BillingSetup.TierOf(await EntitlementsAsync(ada, personal), "arxtic").Should().Be("free");
    }

    // --- Round 2 ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Stripe's real order at renewal: the period advances while the subscription stays active (the invoice is a draft
    /// for about an hour), then the charge fails. Usage in that hour comes from the new grant; the failure caps the
    /// grant at what was used; the payment restores it whole.
    /// </summary>
    [Theory]
    [InlineData("webhook")]
    [InlineData("usage")]
    public async Task PastDue_InStripesRealOrder_CapsTheGrantAtWhatWasUsed_UntilPaid(string firstTouch)
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 50);
        (await owner.Client.PutAsync($"/api/workspaces/{team}/billing/on-demand",
            System.Net.Http.Json.JsonContent.Create(new { enabled = true, spendLimitUsd = 1000 }))).StatusCode.Should().Be(HttpStatusCode.OK);
        var chaox = s.Factory.ClientFor(TestTokens.Service("chaox-service"));

        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(1));
        s.Stripe.Renew(subscription); // still active: the renewal invoice is a draft for about an hour
        if (firstTouch == "webhook")
            (await s.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        // Usage in that hour isn't blocked: 10 USD from the new period's 500 USD.
        await chaox.UseAsync(Usage(team, owner, 200_000, "early"));
        var running = await chaox.PostJsonAsync("/v1/usage/reservations", Usage(team, owner, 1, "unpaid"), HttpStatusCode.Created);
        (await PoolAsync(owner, team)).Str("includedUsd").Should().Be("500.000000");

        // The charge fails: the grant is cut to what's used, and on-demand usage stops.
        s.Factory.Time.Advance(TimeSpan.FromHours(1));
        subscription.Status = "past_due";
        (await s.SendEventAsync("invoice.payment_failed", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");
        var cut = await PoolAsync(owner, team);
        cut.Str("includedUsd").Should().Be("10.000000");
        cut.Str("availableUsd").Should().Be("0.000000");
        cut.GetProperty("spendLimitUsd").ValueKind.Should().Be(JsonValueKind.Null);
        (await chaox.PostJsonAsync("/v1/usage/reservations", Usage(team, owner, 100, "blocked"), HttpStatusCode.PaymentRequired))
            .Code().Should().Be("usage-limit");

        // What was running and used 490 USD while unpaid comes out of nothing included (and isn't billed on-demand).
        await chaox.PostJsonAsync($"/v1/usage/reservations/{running.Str("reservationId")}/commit", new { quantity = 9_800_000 }, HttpStatusCode.OK);
        var spent = await PoolAsync(owner, team);
        spent.Str("includedUsedUsd").Should().Be("10.000000");
        spent.Str("onDemandUsd").Should().Be("490.000000");
        spent.Str("onDemandBilledUsd").Should().Be("0.000000");

        // Paid two days later: the whole 500 USD grant is back (not prorated), and on-demand usage.
        s.Factory.Time.Advance(TimeSpan.FromDays(2));
        subscription.Status = "active";
        (await s.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");
        var paid = await PoolAsync(owner, team);
        paid.Str("includedUsd").Should().Be("500.000000");
        paid.Str("includedRemainingUsd").Should().Be("490.000000");
        paid.Str("spendLimitUsd").Should().Be("1000.000000");
    }

    [Fact]
    public async Task PastDue_PaidAfterTheGracePeriod_GetsTheWholeGrant_EvenIfTheEventsComeOutOfOrder()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 10);
        var chaox = s.Factory.ClientFor(TestTokens.Service("chaox-service"));

        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(5));
        s.Stripe.Renew(subscription);
        subscription.Status = "past_due";
        (await s.SendEventAsync("invoice.payment_failed", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");

        // The grace period is over: Free's features; credit still works.
        s.Factory.Time.Advance(TimeSpan.FromDays(8));
        BillingSetup.TierOf(await EntitlementsAsync(owner, team), "chaox").Should().Be("free");
        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/dev/credit", new { amountUsd = 1 }, HttpStatusCode.OK);
        await chaox.PostJsonAsync("/v1/usage/reservations", Usage(team, owner, 100, "lapsed"), HttpStatusCode.Created);

        // Paid on day 8: the full 100 USD for 10 seats, not prorated; a stale failure event afterwards changes nothing.
        subscription.Status = "active";
        (await s.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");
        (await PoolAsync(owner, team)).Str("includedUsd").Should().Be("100.000000");
        BillingSetup.TierOf(await EntitlementsAsync(owner, team), "chaox").Should().Be("team");
        (await s.SendEventAsync("invoice.payment_failed", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");
        (await PoolAsync(owner, team)).Str("includedUsd").Should().Be("100.000000");
    }

    [Fact]
    public async Task MonthlyToYearly_CarriesTheMonthsOveruse_IntoTheYear()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 100);
        var chaox = s.Factory.ClientFor(TestTokens.Service("chaox-service"));
        var monthStart = subscription.PeriodStart;
        var monthLength = subscription.PeriodEnd - monthStart;

        // The month's whole 1,000 USD pool on day one, then Yearly a tenth of the way into the month.
        s.Factory.Time.Advance(TimeSpan.FromHours(2));
        await chaox.UseAsync(Usage(team, owner, 20_000_000, "month"));
        s.Factory.Time.SetUtcNow(monthStart + monthLength / 10);
        await owner.Client.ConfirmPlanAsync($"/api/workspaces/{team}/billing/changes",
            new { products = new[] { "chaox" }, interval = "yearly", seats = 100 }, HttpStatusCode.OK);

        // Stripe credits nine tenths of the month; the 900 USD used ahead of time is charged to the year.
        var pool = await PoolAsync(owner, team);
        pool.Str("includedUsd").Should().Be("12000.000000");
        pool.Str("includedUsedUsd").Should().Be("900.000000");
        pool.Str("includedRemainingUsd").Should().Be("11100.000000");
    }

    [Fact]
    public async Task ADuplicateWhoseRefundFails_StaysPending_AndTheWorkerRetriesUntilRefundedAndCancelled()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        var first = await s.SubscribeAsync(ada, personal, "chaox", "pro");
        var duplicate = new FakeStripe.FakeSubscription
        {
            Id = "sub_dup", Customer = first.Customer, Metadata = new() { ["workspace_id"] = personal },
            PeriodStart = s.Factory.Time.GetUtcNow().UtcDateTime, PeriodEnd = s.Factory.Time.GetUtcNow().UtcDateTime.AddMonths(1)
        };
        duplicate.Items.AddRange(first.Items);
        s.Stripe.Subscriptions[duplicate.Id] = duplicate;

        // Stripe refuses the refund: the duplicate is recorded, not cancelled (refund first), and shown as pending.
        s.Stripe.FailNextRefunds = 2;
        var (payload, signature) = FakeStripe.Event("evt_dup", "customer.subscription.created", BillingSetup.SubscriptionObject(duplicate), s.Factory.Time);
        (await ApiExtensions.ReadAsync(await s.PostEventAsync(payload, signature), HttpStatusCode.OK)).Str("outcome").Should().Be("duplicate-pending");
        (await ApiExtensions.ReadAsync(await s.PostEventAsync(payload, signature), HttpStatusCode.OK)).Str("outcome").Should().Be("duplicate");
        duplicate.Status.Should().Be("active");
        var pending = (await ada.Client.GetJsonAsync($"/api/workspaces/{personal}/billing")).GetProperty("duplicateSubscription");
        pending.Str("status").Should().Be("pending");

        // Retried with backoff by the billing worker.
        (await s.RunAsync(new ResolveDuplicateSubscriptionsCommand())).Should().Be(0, "waiting for the backoff");
        s.Factory.Time.Advance(TimeSpan.FromSeconds(31));
        (await s.RunAsync(new ResolveDuplicateSubscriptionsCommand())).Should().Be(0, "the second refund attempt fails too");
        s.Factory.Time.Advance(TimeSpan.FromMinutes(2));
        s.Stripe.FailNextCancels = 1;
        (await s.RunAsync(new ResolveDuplicateSubscriptionsCommand())).Should().Be(0, "refunded, but the cancellation failed");
        s.Stripe.RefundedSubscriptions.Should().Equal("sub_dup");
        duplicate.Status.Should().Be("active");
        s.Factory.Time.Advance(TimeSpan.FromMinutes(5));
        (await s.RunAsync(new ResolveDuplicateSubscriptionsCommand())).Should().Be(1);
        duplicate.Status.Should().Be("canceled");
        s.Stripe.RefundedSubscriptions.Should().Equal("sub_dup");

        var done = (await ada.Client.GetJsonAsync($"/api/workspaces/{personal}/billing")).GetProperty("duplicateSubscription");
        done.Str("status").Should().Be("cancelled");
        done.GetProperty("refunded").GetBoolean().Should().BeTrue();
        (await s.RunAsync(new ResolveDuplicateSubscriptionsCommand())).Should().Be(0);
    }

    [Fact]
    public async Task EnforcingSeats_GoesThroughEveryDueSubscription()
    {
        await using var s = BillingSetup.Create();
        var subscriptions = new List<FakeStripe.FakeSubscription>();
        for (var i = 0; i < 5; i++)
        {
            var owner = new TestUser(s.Factory, $"Owner{i}");
            var team = (await owner.CreateTeamAsync($"Team {i}", $"team-{i}")).Str("id");
            var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 1);
            subscription.Items[0] = subscription.Items[0] with { Quantity = 1 };
            await s.Factory.WithScopeAsync(async sp =>
            {
                var db = sp.GetRequiredService<AccountsDbContext>();
                var workspace = await db.Workspaces.Include(w => w.Members).SingleAsync(w => w.Id == team);
                var extra = new TestUser(s.Factory, $"Extra{i}");
                await extra.MeAsync();
                workspace.AddMember(await db.Accounts.SingleAsync(a => a.Sub == extra.Sub), Accounts.Domain.Workspaces.WorkspaceRole.Member,
                    Accounts.Domain.Workspaces.MembershipCaps.None, DateTime.UtcNow);
                await db.SaveChangesAsync();
            });
            subscriptions.Add(subscription);
        }

        // Pages of two: every one of the five is raised in one run.
        s.Factory.Time.SetUtcNow(subscriptions[0].PeriodEnd.AddMinutes(-30));
        (await s.RunAsync(new EnforcePaidSeatsCommand(BatchSize: 2))).Should().Be(5);
        subscriptions.Should().OnlyContain(sub => sub.Items.Single().Quantity == 2);
    }

    // --- Round 3 ---------------------------------------------------------------------------------------------

    private static decimal Usd(JsonElement pool, string field) =>
        decimal.Parse(pool.Str(field), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// A seat added in the hour after renewal is invoiced and paid at once; its proration lines run to the period end.
    /// That invoice doesn't pay for the period: when the renewal invoice fails, the grant is still capped.
    /// </summary>
    [Fact]
    public async Task APaidProrationInvoice_DoesNotPayForThePeriod()
    {
        await using var s = BillingSetup.Create();
        s.Factory.Time.SetUtcNow(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 50);

        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(1));
        s.Stripe.Renew(subscription);
        s.Stripe.Invoices[$"in_{subscription.Id}"] = new StripeInvoice($"in_{subscription.Id}", "draft", subscription.Id,
            [subscription.PeriodEnd], "subscription_cycle");
        (await s.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        // The account center refuses changes until the renewal is paid; a seat added in the Dashboard is invoiced at once.
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/changes",
            new { products = new[] { "chaox" }, interval = "monthly", seats = 51 }, HttpStatusCode.Conflict)).Code().Should().Be("period-unpaid");
        subscription.Items[0] = subscription.Items[0] with { Quantity = 51 };
        (await s.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        s.Stripe.Invoices["in_proration"] = new StripeInvoice("in_proration", "paid", subscription.Id, [subscription.PeriodEnd],
            "subscription_update");
        (await s.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(subscription, "in_proration"))).Should().Be("applied");

        // The 1,530 USD renewal invoice fails 50 minutes later.
        s.Factory.Time.Advance(TimeSpan.FromMinutes(50));
        subscription.Status = "past_due";
        s.Stripe.Invoices[$"in_{subscription.Id}"] = new StripeInvoice($"in_{subscription.Id}", "open", subscription.Id,
            [subscription.PeriodEnd], "subscription_cycle");
        (await s.SendEventAsync("invoice.payment_failed", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");
        var capped = await PoolAsync(owner, team);
        capped.Str("includedUsd").Should().Be("0.000000");
        capped.Str("availableUsd").Should().Be("0.000000");
        s.Factory.Time.Advance(TimeSpan.FromDays(10)); // suspended
        (await PoolAsync(owner, team)).Str("availableUsd").Should().Be("0.000000");

        // The renewal invoice is paid: 500 USD plus the extra seat's prorated 10 USD.
        subscription.Status = "active";
        s.Stripe.Invoices[$"in_{subscription.Id}"] = new StripeInvoice($"in_{subscription.Id}", "paid", subscription.Id,
            [subscription.PeriodEnd], "subscription_cycle");
        (await s.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");
        Usd(await PoolAsync(owner, team), "includedUsd").Should().BeInRange(509.99m, 510m);
    }

    /// <summary>Stripe cancels a subscription for non-payment two weeks after the renewal failed: Free starts then.</summary>
    [Fact]
    public async Task CancelledForNonPayment_StartsFreeWhenItEnded_WithoutTheUnpaidGrant()
    {
        await using var s = BillingSetup.Create();
        s.Factory.Time.SetUtcNow(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 50);
        var chaox = s.Factory.ClientFor(TestTokens.Service("chaox-service"));

        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(1));
        s.Stripe.Renew(subscription);
        (await s.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        s.Factory.Time.Advance(TimeSpan.FromHours(1));
        subscription.Status = "past_due";
        (await s.SendEventAsync("invoice.payment_failed", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");
        (await PoolAsync(owner, team)).Str("availableUsd").Should().Be("0.000000");

        s.Factory.Time.Advance(TimeSpan.FromDays(14));
        var cancelledAt = s.Factory.Time.GetUtcNow().UtcDateTime;
        subscription.Status = "canceled";
        (await s.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        var summary = await owner.Client.GetJsonAsync($"/api/workspaces/{team}/usage");
        summary.GetProperty("periodStart").GetDateTime().Should().Be(cancelledAt, "Free starts when Stripe ended it");
        var pool = summary.GetProperty("pool");
        pool.Str("includedUsd").Should().Be("0.000000", "a free team has no included usage");
        pool.Str("availableUsd").Should().Be("0.000000");

        // The unpaid period's grant never comes back: not with usage, and not with a late payment of its invoice.
        // A run in the team uses the owner's own included usage now.
        await chaox.PostJsonAsync("/v1/usage/reservations", Usage(team, owner, 100, "after-cancel"), HttpStatusCode.Created);
        (await PoolAsync(owner, team)).Str("reservedUsd").Should().Be("0.000000");
        s.Stripe.Invoices[$"in_{subscription.Id}"] = new StripeInvoice($"in_{subscription.Id}", "paid", subscription.Id,
            [subscription.PeriodEnd], "subscription_cycle");
        await s.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(subscription));
        (await PoolAsync(owner, team)).Str("availableUsd").Should().Be("0.000000");
    }

    [Fact]
    public async Task CancelledForNonPayment_APersonalWorkspaceGetsFreesAllowance()
    {
        await using var s = BillingSetup.Create();
        s.Factory.Time.SetUtcNow(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        var free = (await PoolAsync(ada, personal)).Str("includedUsd");
        var subscription = await s.SubscribeAsync(ada, personal, "chaox", "pro");

        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(1));
        s.Stripe.Renew(subscription);
        (await s.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        s.Factory.Time.Advance(TimeSpan.FromHours(1));
        subscription.Status = "past_due";
        (await s.SendEventAsync("invoice.payment_failed", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");
        s.Factory.Time.Advance(TimeSpan.FromDays(14));
        subscription.Status = "canceled";
        (await s.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");

        var pool = await PoolAsync(ada, personal);
        pool.Str("includedUsd").Should().Be(free);
        pool.Str("includedRemainingUsd").Should().Be(free);
    }

    /// <summary>Monthly to Yearly is charged at once (a proration invoice): the new year counts as paid.</summary>
    [Fact]
    public async Task AnIntervalChange_PaysForTheNewPeriod()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 10);
        s.Factory.Time.Advance(TimeSpan.FromHours(1));
        await owner.Client.ConfirmPlanAsync($"/api/workspaces/{team}/billing/changes",
            new { products = new[] { "chaox" }, interval = "yearly", seats = 10 }, HttpStatusCode.OK);

        // Months later a seat added in the Dashboard isn't paid: past due, but the year was.
        s.Factory.Time.Advance(TimeSpan.FromDays(100));
        subscription.Status = "past_due";
        s.Stripe.Invoices["in_seat"] = new StripeInvoice("in_seat", "open", subscription.Id, [subscription.PeriodEnd], "subscription_update");
        (await s.SendEventAsync("invoice.payment_failed", BillingSetup.InvoiceObject(subscription, "in_seat"))).Should().Be("applied");
        (await PoolAsync(owner, team)).Str("includedUsd").Should().Be("1200.000000");
    }

    /// <summary>
    /// The refund went through but its answer was lost, and the retry comes after Stripe's 24-hour idempotency
    /// window: the resolver finds the refund it made instead of failing on "already refunded", then cancels.
    /// </summary>
    [Fact]
    public async Task ADuplicateRefundWhoseAnswerWasLost_IsFoundAfterTheIdempotencyWindow()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        var first = await s.SubscribeAsync(ada, personal, "chaox", "pro");
        var duplicate = new FakeStripe.FakeSubscription
        {
            Id = "sub_dup", Customer = first.Customer, Metadata = new() { ["workspace_id"] = personal },
            PeriodStart = s.Factory.Time.GetUtcNow().UtcDateTime, PeriodEnd = s.Factory.Time.GetUtcNow().UtcDateTime.AddMonths(1)
        };
        duplicate.Items.AddRange(first.Items);
        s.Stripe.Subscriptions[duplicate.Id] = duplicate;

        s.Stripe.LoseNextRefundResponses = 1;
        (await s.SendEventAsync("customer.subscription.created", BillingSetup.SubscriptionObject(duplicate))).Should().Be("duplicate-pending");
        s.Stripe.Refunds["pi_sub_dup"].Should().ContainSingle();
        duplicate.Status.Should().Be("active");

        s.Factory.Time.Advance(TimeSpan.FromHours(25));
        (await s.RunAsync(new ResolveDuplicateSubscriptionsCommand())).Should().Be(1);
        duplicate.Status.Should().Be("canceled");
        s.Stripe.Refunds["pi_sub_dup"].Should().ContainSingle("the payment is refunded once");
        var notice = (await ada.Client.GetJsonAsync($"/api/workspaces/{personal}/billing")).GetProperty("duplicateSubscription");
        notice.Str("status").Should().Be("cancelled");
        notice.GetProperty("refunded").GetBoolean().Should().BeTrue();
    }

    // --- Follow-ups ----------------------------------------------------------------------------------------------

    public static TheoryData<string, object> ChangesInTheHourAfterRenewal => new()
    {
        { "yearly", new { products = new[] { "chaox" }, interval = "yearly", seats = 10 } },
        { "add a product", new { products = new[] { "chaox", "arxtic" }, interval = "monthly", seats = 10 } },
        { "all apps", new { products = new[] { "all-apps" }, interval = "monthly", seats = 10 } },
        { "more seats", new { products = new[] { "chaox" }, interval = "monthly", seats = 11 } },
        { "fewer seats", new { products = new[] { "chaox" }, interval = "monthly", seats = 9 } },
    };

    /// <summary>
    /// Stripe charges the renewal invoice about an hour after the period starts. Until it's paid, plan changes are
    /// refused: Monthly to Yearly would otherwise start a new, paid period over an unpaid one.
    /// </summary>
    [Theory]
    [MemberData(nameof(ChangesInTheHourAfterRenewal))]
    public async Task PlanChanges_WaitUntilTheRenewalIsPaid(string change, object plan)
    {
        _ = change;
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 10);
        var url = $"/api/workspaces/{team}/billing";
        (await owner.Client.PostJsonAsync($"{url}/changes/preview", plan, HttpStatusCode.OK)).Should().NotBeNull("the first period is paid");

        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(1));
        s.Stripe.Renew(subscription);
        s.Stripe.Invoices[$"in_{subscription.Id}"] = new StripeInvoice($"in_{subscription.Id}", "draft", subscription.Id,
            [subscription.PeriodEnd], "subscription_cycle");
        (await s.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        var updates = s.Stripe.Updates.Count;

        (await owner.Client.PostJsonAsync($"{url}/changes/preview", plan, HttpStatusCode.Conflict)).Code().Should().Be("period-unpaid");
        (await owner.Client.PostJsonAsync($"{url}/changes", plan, HttpStatusCode.Conflict)).Code().Should().Be("period-unpaid");
        s.Stripe.Updates.Count.Should().Be(updates, "nothing reached Stripe");
        (await owner.Client.GetJsonAsync(url)).GetProperty("subscription").GetProperty("plan").Str("label")
            .Should().Be("Team · Chaox · Monthly");
        // Credit can still be bought.
        await owner.Client.PostJsonAsync($"{url}/credit", new { pack = "credit_pack_10" }, HttpStatusCode.OK);

        // Paid: the change goes through, even before the invoice.paid webhook (the latest invoice is read).
        s.Stripe.Invoices[$"in_{subscription.Id}"] = new StripeInvoice($"in_{subscription.Id}", "paid", subscription.Id,
            [subscription.PeriodEnd], "subscription_cycle");
        await owner.Client.ConfirmPlanAsync($"{url}/changes", plan, HttpStatusCode.OK);
    }

    [Fact]
    public async Task APaidProrationInvoice_DoesNotUnlockPlanChanges_ButTheRenewalWebhookDoes()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 10);
        var yearly = new { products = new[] { "chaox" }, interval = "yearly", seats = 10 };

        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(1));
        s.Stripe.Renew(subscription);
        s.Stripe.Invoices[$"in_{subscription.Id}"] = new StripeInvoice("in_proration", "paid", subscription.Id, [subscription.PeriodEnd],
            "subscription_update"); // the latest invoice is a paid proration
        (await s.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/changes", yearly, HttpStatusCode.Conflict))
            .Code().Should().Be("period-unpaid");

        s.Stripe.Invoices["in_renewal"] = new StripeInvoice("in_renewal", "paid", subscription.Id, [subscription.PeriodEnd],
            "subscription_cycle");
        (await s.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(subscription, "in_renewal"))).Should().Be("applied");
        await owner.Client.ConfirmPlanAsync($"/api/workspaces/{team}/billing/changes", yearly, HttpStatusCode.OK);
    }

    [Fact]
    public async Task ACatalogChange_RaisesEveryRevisionFirst_ThenEveryAccountGetsTheNewClaims()
    {
        var writer = new RecordingClaimWriter();
        await using var factory = new AccountsApiFactory(configureServices: services =>
            services.AddSingleton<IClaimWriter>(writer));
        var ada = new TestUser(factory, "Ada");
        var bob = new TestUser(factory, "Bob");
        var team = (await ada.CreateTeamAsync("Acme", "acme")).Str("id");
        await ada.AddMemberAsync(team, bob);
        var fingerprint = factory.Services.GetRequiredService<CatalogFingerprint>();
        Task<int> RunAsync() => factory.WithScopeAsync(sp =>
            sp.GetRequiredService<MediatR.IMediator>().Send(new RefreshClaimsForCatalogCommand(BatchSize: 1)));
        Task<Dictionary<string, long>> RevisionsAsync() => factory.WithScopeAsync(sp =>
            sp.GetRequiredService<AccountsDbContext>().Workspaces.ToDictionaryAsync(w => w.Id, w => w.ClaimRevision));
        async Task SetStoredAsync(string value, DateTime writtenBy)
        {
            await factory.WithScopeAsync(async sp =>
            {
                var db = sp.GetRequiredService<AccountsDbContext>();
                var state = await db.SystemStates.FirstOrDefaultAsync(x => x.Key == SystemState.CatalogFingerprint);
                if (state is null)
                    db.SystemStates.Add(SystemState.Create(SystemState.CatalogFingerprint, value, writtenBy));
                else
                    state.Set(value, writtenBy);
                await db.SaveChangesAsync();
            });
        }
        await factory.ProcessClaimSyncAsync();
        writer.Written.Clear();

        // An older pod stored another catalog: this one doesn't write claims meanwhile.
        await SetStoredAsync("an older catalog", fingerprint.ProcessStartedAt.AddDays(-1));
        await factory.WithScopeAsync(async sp => await sp.GetRequiredService<IAccountsDbContext>().EnqueueWorkspaceClaimSyncAsync(team));
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            db.ClaimSyncRequests.Add(ClaimSyncRequest.For((await db.Accounts.FirstAsync()).Id, DateTime.UtcNow.AddYears(-1)));
            await db.SaveChangesAsync();
        });
        (await factory.ProcessClaimSyncAsync()).Should().Be(0, "a process with another catalog postpones");
        writer.Written.Should().BeEmpty();

        // This (newer) process stores its catalog and raises every v in one transaction, then queues everyone.
        var before = await RevisionsAsync();
        (await RunAsync()).Should().Be(2);
        var after = await RevisionsAsync();
        after.Should().OnlyContain(r => r.Value == before[r.Key] + 1);
        (await RunAsync()).Should().Be(0, "nothing changed since");

        // Every account's claim now carries the new v (and the catalog's entitlements).
        while (await factory.ProcessClaimSyncAsync() > 0)
        {
        }
        writer.Written.Keys.Should().HaveCount(2);
        foreach (var claims in writer.Written.Values)
        {
            using var chaox = System.Text.Json.JsonDocument.Parse(claims["chaox"]);
            foreach (var entry in chaox.RootElement.EnumerateArray())
                entry.GetProperty("v").GetInt64().Should().Be(after[entry.Str("id")]);
        }

        // A process started before the stored fingerprint was written leaves it alone.
        await SetStoredAsync("a newer catalog", fingerprint.ProcessStartedAt.AddMinutes(5));
        (await RunAsync()).Should().Be(0);
    }

    /// <summary>Keeps the last claims written per user.</summary>
    private sealed class RecordingClaimWriter : IClaimWriter
    {
        public System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> Written { get; } = new();

        public Task<ClaimWriteResult> WriteAsync(string sub, IReadOnlyDictionary<string, string> claimsByProduct, CancellationToken cancellationToken)
        {
            Written[sub] = claimsByProduct;
            return Task.FromResult(ClaimWriteResult.Written);
        }
    }
}
