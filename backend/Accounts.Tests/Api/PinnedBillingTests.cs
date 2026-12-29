using System.Net;
using Accounts.Application.Billing;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

public sealed class PinnedBillingTests
{
    [Fact]
    public async Task Webhooks_require_exact_pinned_prices_even_for_retired_plans_and_usage()
    {
        const string old = "chaox_pro_monthly";
        const string current = "new_chaox_price";
        await using var setup = BillingSetup.Create(extension: catalog =>
        {
            catalog.Billing!.Items[old].Retired = true;
            catalog.Billing.Items[current] = new()
            {
                Product = "chaox", Tier = "pro", Interval = "monthly", UnitAmountUsd = 25, IncludedUsageUsd = 10
            };
        });
        foreach (var (key, price) in setup.Stripe.Prices)
            setup.Stripe.Prices[key] = price with { ManagedBy = "accounts-stripe-bootstrap" };
        var owner = new TestUser(setup.Factory, "buyer");
        var workspace = await owner.PersonalIdAsync();
        var subscription = await setup.SubscribeAsync(owner, workspace, "chaox", "pro");
        var prices = setup.Stripe.Prices;
        setup.Factory.Services.GetRequiredService<CatalogRuntime>().Activate("revision",
            new("evidence", setup.Stripe.MeterId, prices.ToDictionary(p => p.Key, p => p.Value.Id)));
        var line = Assert.Single(subscription.Items);
        var body = BillingSetup.SubscriptionObject(subscription);
        const string type = "customer.subscription.updated";

        async Task Reject(int index, StripePrice price)
        {
            var original = subscription.Items[index];
            subscription.Items[index] = original with { Price = price };
            var id = setup.NextEventId();
            var (payload, signature) = FakeStripe.Event(id, type, body, setup.Factory.Time);
            using var response = await setup.PostEventAsync(payload, signature);
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            await setup.Factory.WithScopeAsync(async sp =>
            {
                var db = sp.GetRequiredService<AccountsDbContext>();
                Assert.False(await db.ProcessedStripeEvents.AnyAsync(e => e.EventId == id));
            });
            subscription.Items[index] = original;
        }

        var active = prices[current];
        Assert.Equal(active, line.Price);
        Assert.Equal("applied", await setup.SendEventAsync(type, body));
        await Reject(0, active with { Id = "price_foreign" });
        await Reject(0, active with { UnitAmountCents = 1 });
        await Reject(0, active with { ProductId = "another_product" });
        await Reject(0, active with { IntervalCount = 3 });
        await Reject(0, active with { Active = false });
        await Reject(0, active with { LookupKey = null });
        var retired = prices[old] with { LookupKey = null, Active = false };
        subscription.Items[0] = line with { Price = retired };
        Assert.Equal("applied", await setup.SendEventAsync(type, body));
        await Reject(0, retired with { Id = active.Id });
        await Reject(0, retired with { UnitAmountCents = 1 });

        var meter = prices.Values.Single(p => p.Metered && p.Interval == "month");
        subscription.Items.Add(new("si_meter", meter, 1, null, null));
        Assert.Equal("applied", await setup.SendEventAsync(type, body));
        await Reject(1, meter with { Id = "price_other_meter" });
        await Reject(1, meter with { MeterId = "mtr_foreign" });
        await Reject(1, meter with { IntervalCount = 3 });
        await Reject(1, meter with { UnitAmountCents = 2 });
        await Reject(1, meter with { ProductId = active.ProductId });
        await Reject(1, prices.Values.Single(p => p.Metered && p.Interval == "year"));
        await setup.Factory.WithScopeAsync(async sp =>
        {
            var billing = await sp.GetRequiredService<AccountsDbContext>().WorkspaceBillings.SingleAsync();
            Assert.Equal(old, Assert.Single(billing.Items).Item);
            Assert.Equal("si_meter", billing.OnDemandItemId);
        });
    }

    [Fact]
    public async Task Invalid_licensed_quantities_or_empty_live_subscriptions_preserve_previous_grants()
    {
        await using var setup = BillingSetup.Create();
        var prices = setup.Stripe.Prices;
        foreach (var (key, price) in prices)
            prices[key] = price with { ManagedBy = "accounts-stripe-bootstrap" };
        var owner = new TestUser(setup.Factory, "subscriber");
        var workspace = await owner.PersonalIdAsync();
        var subscription = await setup.SubscribeAsync(owner, workspace, "chaox", "pro");
        setup.Factory.Services.GetRequiredService<CatalogRuntime>().Activate("revision",
            new("evidence", setup.Stripe.MeterId, prices.ToDictionary(p => p.Key, p => p.Value.Id)));
        var line = Assert.Single(subscription.Items);
        foreach (var quantity in new long?[] { 0, -1, 100_001, long.MaxValue, null })
        {
            subscription.Items.Clear();
            if (quantity.HasValue)
                subscription.Items.Add(line with { Quantity = quantity.Value });
            var id = setup.NextEventId();
            var (payload, signature) = FakeStripe.Event(id, "customer.subscription.updated",
                BillingSetup.SubscriptionObject(subscription), setup.Factory.Time);
            using var response = await setup.PostEventAsync(payload, signature);
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            await setup.Factory.WithScopeAsync(async sp =>
            {
                var db = sp.GetRequiredService<AccountsDbContext>();
                Assert.False(await db.ProcessedStripeEvents.AnyAsync(e => e.EventId == id));
                var previous = Assert.Single((await db.WorkspaceBillings.SingleAsync()).Items);
                Assert.Equal("chaox_pro_monthly", previous.Item);
                Assert.Equal(1, previous.Quantity);
            });
            var grants = await owner.Client.GetJsonAsync($"/api/workspaces/{workspace}/entitlements");
            Assert.Equal("pro", BillingSetup.TierOf(grants, "chaox"));
        }
    }

    private static async Task<StripeCheckoutSession> Checkout(BillingSetup setup)
    {
        var owner = new TestUser(setup.Factory, "customer");
        var workspace = await owner.PersonalIdAsync();
        var checkout = await owner.Client.PostJsonAsync($"/api/workspaces/{workspace}/billing/checkout",
            new { product = "chaox", tier = "pro", interval = "monthly" }, HttpStatusCode.OK);
        return setup.Stripe.Sessions[FakeStripe.SessionIdFrom(checkout.Str("url"))];
    }

    private static object Event(StripeCheckoutSession session) => new
    {
        id = session.Id, @object = "checkout.session", mode = "subscription",
        client_reference_id = session.ClientReferenceId, customer = session.CustomerId
    };

    private static Task Verify(BillingSetup setup, string? id, string? subscription = null) =>
        setup.Factory.WithScopeAsync(async sp =>
        {
            var billing = await sp.GetRequiredService<AccountsDbContext>().WorkspaceBillings.SingleAsync();
            Assert.Equal(id, billing.CheckoutSessionId);
            Assert.Equal(subscription, billing.StripeSubscriptionId);
        });

    [Fact]
    public async Task Expiry_event_rechecks_provider_and_only_clears_the_same_abandoned_session()
    {
        await using var setup = BillingSetup.Create();
        var session = await Checkout(setup);
        const string type = "checkout.session.expired";
        var body = Event(session);
        Assert.Equal("ignored", await setup.SendEventAsync(type, body));
        await Verify(setup, session.Id);
        setup.Stripe.Sessions[session.Id] = session with { Status = "expired" };
        Assert.Equal("checkout-expired", await setup.SendEventAsync(type, body, "evt_expired"));
        Assert.Equal("duplicate", await setup.SendEventAsync(type, body, "evt_expired"));
        await Verify(setup, null);
        var replacement = await Checkout(setup);
        Assert.Equal("ignored", await setup.SendEventAsync(type, body));
        await Verify(setup, replacement.Id);
    }

    [Fact]
    public async Task Missed_expiry_needs_exact_terminal_provider_confirmation()
    {
        await using var setup = BillingSetup.Create();
        var session = await Checkout(setup);
        setup.Factory.Time.Advance(TimeSpan.FromDays(2));
        var expired = session with { Status = "expired" };
        var sweep = new ReconcileAbandonedCheckoutsCommand();
        setup.Stripe.Sessions.TryRemove(session.Id, out _);
        Assert.Equal(0, await setup.RunAsync(sweep));
        foreach (var unsafeState in new[]
        {
            session, expired with { PaymentStatus = "paid" }, expired with { SubscriptionId = "sub_slow" },
            expired with { PaymentIntentId = "pi_inflight" }, expired with { CustomerId = "cus_other" },
            expired with { ClientReferenceId = "other" }, expired with { Metadata = new Dictionary<string, string>() },
            expired with { Mode = "payment" }, expired with { Id = "cs_other" }
        })
        {
            setup.Stripe.Sessions[session.Id] = unsafeState;
            Assert.Equal(0, await setup.RunAsync(sweep));
            await Verify(setup, session.Id);
        }
        setup.Stripe.Sessions[session.Id] = expired;
        Assert.Equal(1, await setup.RunAsync(sweep));
        await Verify(setup, null);
    }

    [Fact]
    public async Task Paid_checkout_with_delayed_completion_cannot_be_cleared_by_expiration()
    {
        await using var setup = BillingSetup.Create();
        var session = await Checkout(setup);
        var subscription = setup.Stripe.CompleteSubscriptionCheckout(session.Id);
        setup.Factory.Time.Advance(TimeSpan.FromDays(2));
        Assert.Equal(0, await setup.RunAsync(new ReconcileAbandonedCheckoutsCommand()));
        Assert.Equal("ignored", await setup.SendEventAsync("checkout.session.expired", Event(session)));
        await Verify(setup, session.Id);
        Assert.Equal("applied", await setup.SendEventAsync("checkout.session.completed", Event(session)));
        await Verify(setup, null, subscription.Id);
    }
}
