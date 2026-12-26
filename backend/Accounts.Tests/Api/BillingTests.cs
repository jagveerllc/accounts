using Accounts.Application.Common;
using MediatR;
using System.Net;
using System.Text.Json;
using Accounts.Application.Billing;
using Accounts.Domain.Billing;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

/// <summary>
/// Billing against an in-memory Stripe (<see cref="FakeStripe"/>), with signed webhook events. The example catalog
/// prices Pro at 20 USD a month (10 USD included usage), Team at 30 USD per seat a month (10 USD per seat), All
/// Apps Team at 70 USD per seat a month (25 USD per seat).
/// </summary>
public class BillingTests
{
    private static async Task<string> PersonalAsync(TestUser user) => (await user.MeAsync()).GetProperty("workspaces")[0].Str("id");

    private static Task<JsonElement> BillingAsync(TestUser user, string workspace, HttpStatusCode expected = HttpStatusCode.OK) =>
        user.Client.GetJsonAsync($"/api/workspaces/{workspace}/billing", expected);

    private static Task<JsonElement> EntitlementsAsync(TestUser user, string workspace) =>
        user.Client.GetJsonAsync($"/api/workspaces/{workspace}/entitlements");

    [Fact]
    public async Task Config_AndPricing_ComeFromStripe()
    {
        await using var s = BillingSetup.Create();
        s.Stripe.Prices["chaox_pro_monthly"] = s.Stripe.Prices["chaox_pro_monthly"] with { UnitAmountCents = 1999 };
        var ada = new TestUser(s.Factory, "Ada");

        (await s.Factory.CreateClient().GetJsonAsync("/api/config")).GetProperty("settings").GetProperty("billing").GetBoolean().Should().BeTrue();
        var pricing = await ada.Client.GetJsonAsync("/api/billing/pricing");

        pricing.GetProperty("enabled").GetBoolean().Should().BeTrue();
        var pro = pricing.GetProperty("plans").EnumerateArray().First(p => p.Str("lookupKey") == "chaox_pro_monthly");
        pro.Str("unitAmount").Should().Be("19.99", "the price shown is Stripe's, not the catalog's");
        pro.GetProperty("perSeat").GetBoolean().Should().BeFalse();
        pro.Str("includedUsageUsd").Should().Be("10.000000");
        pricing.GetProperty("plans").EnumerateArray().Should().Contain(p => p.Str("product") == "all-apps" && p.Str("tier") == "team");
        pricing.GetProperty("creditPacks").GetArrayLength().Should().Be(3);
        pricing.Str("contactUrl").Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Checkout_ProOnPersonal_GrantsThePlan_AndAlignsTheUsagePeriod()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);

        var checkout = await ada.Client.PostJsonAsync($"/api/workspaces/{personal}/billing/checkout",
            new { product = "chaox", tier = "pro", interval = "monthly" }, HttpStatusCode.OK);
        checkout.Str("url").Should().StartWith("https://checkout.stripe.test/");
        var request = s.Stripe.SubscriptionCheckouts.Values.Single();
        request.WorkspaceId.Should().Be(personal);
        request.Lines.Should().Equal(new CheckoutLine("price_chaox_pro_monthly", 1));
        request.SuccessUrl.Should().Be($"{AccountsApiFactory.PublicUrl}/w/{personal}/billing?checkout=success");
        request.CancelUrl.Should().EndWith("/billing?checkout=cancelled");
        s.Stripe.Customers.Should().ContainSingle().Which.Value.Should().Be(personal);

        // Nothing changes before Stripe confirms.
        BillingSetup.TierOf(await EntitlementsAsync(ada, personal), "chaox").Should().Be("free");
        (await BillingAsync(ada, personal)).Str("includedUsageUsd").Should().Be("5.000000", "Free includes usage in Personal workspaces");

        s.Factory.Time.Advance(TimeSpan.FromDays(3));
        var sessionId = FakeStripe.SessionIdFrom(checkout.Str("url"));
        var subscription = s.Stripe.CompleteSubscriptionCheckout(sessionId);
        (await s.SendEventAsync("checkout.session.completed", new { id = sessionId, @object = "checkout.session", client_reference_id = personal }))
            .Should().Be("applied");

        var entitlements = await EntitlementsAsync(ada, personal);
        BillingSetup.TierOf(entitlements, "chaox").Should().Be("pro");
        BillingSetup.TierOf(entitlements, "arxtic").Should().Be("free");
        entitlements.Str("includedUsageUsd").Should().Be("15.000000", "the Pro item's 10 USD plus Free's Personal 5 USD");

        var billing = await BillingAsync(ada, personal);
        billing.Str("includedUsageUsd").Should().Be("15.000000");
        var sub = billing.GetProperty("subscription");
        sub.Str("status").Should().Be("active");
        sub.GetProperty("plan").Str("label").Should().Be("Pro · Chaox · Monthly");
        sub.GetProperty("currentPeriodEnd").GetDateTime().Should().Be(subscription.PeriodEnd);
        billing.GetProperty("permissions").GetProperty("canManage").GetBoolean().Should().BeTrue();

        var usage = await ada.Client.GetJsonAsync($"/api/workspaces/{personal}/usage");
        usage.GetProperty("periodStart").GetDateTime().Should().Be(subscription.PeriodStart, "usage periods follow the billing period");
        usage.GetProperty("periodEnd").GetDateTime().Should().Be(subscription.PeriodEnd);

        // The workspace's members get fresh claims.
        (await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().ClaimSyncRequests.CountAsync())).Should().BeGreaterThan(0);

        // A second checkout goes through the change flow instead.
        (await ada.Client.PostJsonAsync($"/api/workspaces/{personal}/billing/checkout",
            new { product = "arxtic", tier = "pro", interval = "monthly" }, HttpStatusCode.Conflict)).Code().Should().Be("subscription-exists");
    }

    [Theory]
    [InlineData("chaox", "team", "monthly", "wrong-workspace-kind")]
    [InlineData("chaox", "enterprise", "monthly", "contact-sales")]
    [InlineData("nope", "pro", "monthly", "invalid-plan")]
    [InlineData("chaox", "pro", "weekly", "invalid-plan")]
    public async Task Checkout_RefusesWhatIsntSold(string product, string tier, string interval, string code)
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");

        (await ada.Client.PostJsonAsync($"/api/workspaces/{await PersonalAsync(ada)}/billing/checkout",
            new { product, tier, interval }, HttpStatusCode.BadRequest)).Code().Should().Be(code);
        s.Stripe.Sessions.Should().BeEmpty();
    }

    [Fact]
    public async Task Checkout_Team_IsForOwners_WithASeatPerBillableMember()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var admin = new TestUser(s.Factory, "Admin");
        var viewer = new TestUser(s.Factory, "Viewer");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, admin, "admin");
        await owner.AddMemberAsync(team, viewer, "viewer");

        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/checkout",
            new { product = "chaox", tier = "pro", interval = "monthly" }, HttpStatusCode.BadRequest)).Code().Should().Be("wrong-workspace-kind");
        (await admin.Client.PostJsonAsync($"/api/workspaces/{team}/billing/checkout",
            new { product = "chaox", tier = "team", interval = "monthly" }, HttpStatusCode.Forbidden)).Code().Should().Be("owner-only");
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/checkout",
            new { product = "chaox", tier = "team", interval = "monthly", seats = 1 }, HttpStatusCode.BadRequest)).Code().Should().Be("seats-below-members");

        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/checkout",
            new { product = "chaox", tier = "team", interval = "monthly" }, HttpStatusCode.OK);
        s.Stripe.SubscriptionCheckouts.Values.Single().Lines.Single().Quantity.Should().Be(2, "seats default to the billable members (Viewers are free)");
    }

    [Fact]
    public async Task Webhook_IgnoresAnotherCustomersSubscription_BeforeMappingItsPrices()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        var own = await s.SubscribeAsync(ada, personal, "chaox", "pro");

        // The event names Ada's workspace and customer, but Stripe's copy belongs to someone else and has a price the
        // catalog doesn't know: it is ignored, not held for reconciliation.
        var foreign = new FakeStripe.FakeSubscription
        {
            Id = "sub_foreign",
            Customer = "cus_someone_else",
            Metadata = new Dictionary<string, string> { ["workspace_id"] = personal },
            PeriodStart = s.Factory.Time.GetUtcNow().UtcDateTime,
            PeriodEnd = s.Factory.Time.GetUtcNow().UtcDateTime.AddMonths(1)
        };
        foreign.Items.Add(new StripeSubscriptionItem("si_foreign",
            new StripePrice("price_unknown", "not_in_the_catalog", "usd", 500, null, "month", false, true, null), 1, null, null));
        s.Stripe.Subscriptions[foreign.Id] = foreign;
        (await s.SendEventAsync("customer.subscription.updated", new Dictionary<string, object?>
        {
            ["id"] = foreign.Id,
            ["object"] = "subscription",
            ["customer"] = own.Customer,
            ["status"] = "active",
            ["metadata"] = foreign.Metadata
        })).Should().Be("customer-mismatch");

        BillingSetup.TierOf(await EntitlementsAsync(ada, personal), "chaox").Should().Be("pro");
    }

    [Fact]
    public async Task Webhook_RefusesBadSignatures_AndOldOnes()
    {
        await using var s = BillingSetup.Create();
        var data = new { id = "sub_x", @object = "subscription" };

        var (payload, _) = FakeStripe.Event("evt_bad", "customer.subscription.updated", data, s.Factory.Time);
        (await ApiExtensions.ReadAsync(await s.PostEventAsync(payload, "t=1,v1=00"), HttpStatusCode.BadRequest)).Code().Should().Be("invalid-signature");
        (await ApiExtensions.ReadAsync(await s.PostEventAsync(payload, ""), HttpStatusCode.BadRequest)).Code().Should().Be("invalid-signature");

        var (forged, forgedSignature) = FakeStripe.Event("evt_forged", "customer.subscription.updated", data, s.Factory.Time, secret: "whsec_other");
        (await s.PostEventAsync(forged, forgedSignature)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var (old, oldSignature) = FakeStripe.Event("evt_old", "customer.subscription.updated", data, s.Factory.Time, age: TimeSpan.FromMinutes(6));
        (await s.PostEventAsync(old, oldSignature)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "older than the 5 minute tolerance");

        var (fresh, freshSignature) = FakeStripe.Event("evt_fresh", "customer.subscription.updated", data, s.Factory.Time, age: TimeSpan.FromMinutes(4));
        (await s.PostEventAsync(fresh, freshSignature)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Webhook_IsIdempotent_OrderIndependent_AndIgnoresUnknownWorkspaces()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        var subscription = await s.SubscribeAsync(ada, personal, "chaox", "pro");

        // Replays of an event are acknowledged and skipped.
        var (payload, signature) = FakeStripe.Event("evt_replay", "customer.subscription.updated", BillingSetup.SubscriptionObject(subscription), s.Factory.Time);
        (await ApiExtensions.ReadAsync(await s.PostEventAsync(payload, signature), HttpStatusCode.OK)).Str("outcome").Should().Be("applied");
        (await ApiExtensions.ReadAsync(await s.PostEventAsync(payload, signature), HttpStatusCode.OK)).Str("outcome").Should().Be("duplicate");

        // Out of order: Stripe ended the subscription, then an old "created" event arrives first. Both re-read Stripe.
        subscription.Status = "canceled";
        (await s.SendEventAsync("customer.subscription.created", BillingSetup.SubscriptionObject(subscription) )).Should().Be("applied");
        (await BillingAsync(ada, personal)).GetProperty("subscription").Str("status").Should().Be("canceled");
        (await s.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        BillingSetup.TierOf(await EntitlementsAsync(ada, personal), "chaox").Should().Be("free");

        // A subscription of no known workspace is acknowledged (Stripe stops retrying) and logged.
        (await s.SendEventAsync("customer.subscription.updated", new
        {
            id = "sub_elsewhere", @object = "subscription", customer = "cus_elsewhere",
            metadata = new { workspace_id = "ws_01jbx3w2k0nowhere000000000" }
        })).Should().Be("unknown-workspace");
        (await s.SendEventAsync("invoice.paid", new { id = "in_one_time", @object = "invoice", customer = "cus_x" })).Should().Be("ignored");
        (await s.SendEventAsync("customer.created", new { id = "cus_y", @object = "customer" })).Should().Be("ignored");

        var processed = await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().ProcessedStripeEvents.CountAsync());
        processed.Should().Be(7);

        // Event IDs are kept for 30 days, far longer than Stripe redelivers.
        (await s.RunAsync(new PruneProcessedEventsCommand())).Should().Be(0);
        s.Factory.Time.Advance(TimeSpan.FromDays(31));
        (await s.RunAsync(new PruneProcessedEventsCommand())).Should().Be(7);
    }

    [Fact]
    public async Task Webhook_FindsTheWorkspaceByCustomer_WhenTheEventHasNoMetadata()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        var subscription = await s.SubscribeAsync(ada, personal, "chaox", "pro");

        subscription.Status = "past_due";
        (await s.SendEventAsync("invoice.payment_failed", new
        {
            id = "in_1", @object = "invoice", customer = subscription.Customer,
            parent = new { subscription_details = new { subscription = subscription.Id } }
        })).Should().Be("applied");

        (await BillingAsync(ada, personal)).GetProperty("subscription").GetProperty("pastDue").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task PastDue_KeepsEntitlementsForTheGracePeriod_ThenFree()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        var subscription = await s.SubscribeAsync(ada, personal, "chaox", "pro");

        subscription.Status = "past_due";
        (await s.SendEventAsync("invoice.payment_failed", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");
        var billing = await BillingAsync(ada, personal);
        billing.GetProperty("subscription").GetProperty("entitled").GetBoolean().Should().BeTrue();
        billing.GetProperty("subscription").GetProperty("graceEndsAt").GetDateTime()
            .Should().Be(s.Factory.Time.GetUtcNow().UtcDateTime.AddDays(7));
        BillingSetup.TierOf(await EntitlementsAsync(ada, personal), "chaox").Should().Be("pro");

        // A later failure doesn't restart the grace period.
        s.Factory.Time.Advance(TimeSpan.FromDays(3));
        await s.SendEventAsync("invoice.payment_failed", BillingSetup.InvoiceObject(subscription));
        s.Factory.Time.Advance(TimeSpan.FromDays(4) + TimeSpan.FromMinutes(1));
        BillingSetup.TierOf(await EntitlementsAsync(ada, personal), "chaox").Should().Be("free");
        await s.Factory.WithScopeAsync(async sp => await sp.GetRequiredService<AccountsDbContext>().ClaimSyncRequests.ExecuteDeleteAsync());
        (await s.RunAsync(new RefreshTimedEntitlementsCommand())).Should().Be(1, "the claims are refreshed when the grace period ends");
        (await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().ClaimSyncRequests.CountAsync())).Should().Be(1);

        // Paying the invoice restores the plan.
        subscription.Status = "active";
        (await s.SendEventAsync("invoice.paid", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");
        BillingSetup.TierOf(await EntitlementsAsync(ada, personal), "chaox").Should().Be("pro");
        (await BillingAsync(ada, personal)).GetProperty("subscription").GetProperty("pastDue").GetBoolean().Should().BeFalse();
    }

    /// <summary>
    /// A cancelled plan ends at its period end for every product, even though Stripe's
    /// <c>customer.subscription.deleted</c> may come days later: entitlements are Free from that moment, and the billing
    /// worker raises the claim revision and queues the members' claim syncs then.
    /// </summary>
    [Fact]
    public async Task ACancelledPlan_EndsAtThePeriodEnd_AndTheWorkerRefreshesTheClaimsThen()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var member = new TestUser(s.Factory, "Member");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, member);
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 2);
        var memberId = await member.AccountIdAsync();
        Task<long> RevisionAsync() => s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().Workspaces
            .AsNoTracking().Where(w => w.Id == team).Select(w => w.ClaimRevision).SingleAsync());
        Task<List<string>> QueuedAsync() => s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().ClaimSyncRequests
            .AsNoTracking().Select(r => r.AccountId).ToListAsync());
        async Task<JsonElement> ClaimEntryAsync() => JsonDocument.Parse(await s.Factory.WithScopeAsync(async sp =>
                Accounts.Application.ClaimSync.WorkspacesClaimBuilder.SerializeFor("chaox",
                    await sp.GetRequiredService<Accounts.Application.ClaimSync.WorkspacesClaimBuilder>().BuildAsync(memberId, default))))
            .RootElement.EnumerateArray().Single(w => w.Str("id") == team);

        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/cancel", null, HttpStatusCode.OK);
        await s.Factory.WithScopeAsync(async sp => await sp.GetRequiredService<AccountsDbContext>().ClaimSyncRequests.ExecuteDeleteAsync());
        var revision = await RevisionAsync();
        (await s.RunAsync(new RefreshTimedEntitlementsCommand())).Should().Be(0, "nothing is due before the period end");
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddSeconds(-1));
        BillingSetup.TierOf(await EntitlementsAsync(member, team), "chaox").Should().Be("team");
        (await s.RunAsync(new RefreshTimedEntitlementsCommand())).Should().Be(0);

        // The period ends; Stripe hasn't sent the deletion yet, so the subscription still says active.
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd);
        subscription.Status.Should().Be("active");
        BillingSetup.TierOf(await EntitlementsAsync(member, team), "chaox").Should().Be("free");
        var billing = (await BillingAsync(owner, team)).GetProperty("subscription");
        billing.GetProperty("entitled").GetBoolean().Should().BeFalse();
        billing.GetProperty("cancelAtPeriodEnd").GetBoolean().Should().BeTrue();

        (await s.RunAsync(new RefreshTimedEntitlementsCommand())).Should().Be(1, "the claims are refreshed when the plan ends");
        (await RevisionAsync()).Should().Be(revision + 1);
        (await QueuedAsync()).Should().BeEquivalentTo([await owner.AccountIdAsync(), memberId], "every member's claim is synced");
        var entry = await ClaimEntryAsync();
        entry.GetProperty("v").GetInt64().Should().Be(revision + 1);
        entry.GetProperty("products").GetProperty("chaox").Str("tier").Should().Be("free");
        (await s.RunAsync(new RefreshTimedEntitlementsCommand())).Should().Be(0, "once");

        // When Stripe's deletion arrives, the workspace simply stays on Free.
        subscription.Status = "canceled";
        (await s.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        BillingSetup.TierOf(await EntitlementsAsync(member, team), "chaox").Should().Be("free");
        (await ClaimEntryAsync()).GetProperty("products").GetProperty("chaox").Str("tier").Should().Be("free");
    }

    /// <summary>
    /// Resuming before the period end keeps the plan past it: nothing is scheduled, and a renewal that Stripe hasn't
    /// reported yet doesn't cut off a paying customer.
    /// </summary>
    [Fact]
    public async Task AResumedPlan_StaysEntitledPastThePeriodEnd()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 2);

        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/cancel", null, HttpStatusCode.OK);
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddDays(-1));
        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/resume", null, HttpStatusCode.OK);
        (await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().WorkspaceBillings.AsNoTracking()
            .Where(b => b.WorkspaceId == team).Select(b => b.NextEntitlementChangeAt).SingleAsync())).Should().BeNull();

        // Stripe's renewal is late: still Team.
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddHours(2));
        BillingSetup.TierOf(await EntitlementsAsync(owner, team), "chaox").Should().Be("team");
        var billing = (await BillingAsync(owner, team)).GetProperty("subscription");
        billing.GetProperty("entitled").GetBoolean().Should().BeTrue();
        billing.GetProperty("ended").GetBoolean().Should().BeFalse();
        billing.GetProperty("endedAt").ValueKind.Should().Be(JsonValueKind.Null);
        (await s.RunAsync(new RefreshTimedEntitlementsCommand())).Should().Be(0);
    }

    /// <summary>
    /// The billing state says what the Billing page shows: a cancelled plan runs (and can be resumed) until its period
    /// end, and has ended from that moment, before Stripe's deletion event as after it. An ended subscription can't be
    /// resumed, cancelled or changed, and nothing is sent to Stripe for it.
    /// </summary>
    [Fact]
    public async Task ACancelledPlan_HasEnded_FromItsPeriodEnd_BeforeAndAfterStripesDeletion()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 2);
        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/cancel", null, HttpStatusCode.OK);

        // Cancelling, before the period end: the plan runs.
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddSeconds(-1));
        var cancelling = await BillingAsync(owner, team);
        var running = cancelling.GetProperty("subscription");
        running.Str("status").Should().Be("active");
        running.GetProperty("entitled").GetBoolean().Should().BeTrue();
        running.GetProperty("cancelAtPeriodEnd").GetBoolean().Should().BeTrue();
        running.GetProperty("ended").GetBoolean().Should().BeFalse();
        running.GetProperty("endedAt").ValueKind.Should().Be(JsonValueKind.Null);
        cancelling.GetProperty("permissions").GetProperty("canBuyCredit").GetBoolean().Should().BeTrue();

        // At the period end and after it, Stripe's deletion event not here yet: ended, and the workspace is on Free.
        foreach (var at in new[] { subscription.PeriodEnd, subscription.PeriodEnd.AddDays(2) })
        {
            s.Factory.Time.SetUtcNow(at);
            var lapsed = await BillingAsync(owner, team);
            var ended = lapsed.GetProperty("subscription");
            ended.Str("status").Should().Be("active", "it is Stripe's status, until its deletion event");
            ended.GetProperty("entitled").GetBoolean().Should().BeFalse();
            ended.GetProperty("ended").GetBoolean().Should().BeTrue();
            ended.GetProperty("endedAt").GetDateTime().Should().Be(subscription.PeriodEnd);
            ended.GetProperty("pastDue").GetBoolean().Should().BeFalse();
            lapsed.GetProperty("permissions").GetProperty("canBuyCredit").GetBoolean().Should().BeTrue();
            lapsed.GetProperty("onDemand").GetProperty("available").GetBoolean().Should().BeFalse();
            BillingSetup.TierOf(await EntitlementsAsync(owner, team), "chaox").Should().Be("free");
        }

        // It can't be resumed (Stripe can't either), cancelled again or changed: nothing goes to Stripe.
        var updates = s.Stripe.Updates.Count;
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/resume", null, HttpStatusCode.Conflict))
            .Code().Should().Be("subscription-ended");
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/cancel", null, HttpStatusCode.Conflict))
            .Code().Should().Be("subscription-ended");
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/changes/preview",
            new { products = new[] { "chaox" }, interval = "yearly", seats = 2 }, HttpStatusCode.Conflict)).Code().Should().Be("subscription-ended");
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/changes",
            new { products = new[] { "chaox" }, interval = "monthly", seats = 3 }, HttpStatusCode.Conflict)).Code().Should().Be("subscription-ended");
        s.Stripe.Updates.Count.Should().Be(updates);
        subscription.CancelAtPeriodEnd.Should().BeTrue();
        (await BillingAsync(owner, team)).GetProperty("subscription").GetProperty("ended").GetBoolean().Should().BeTrue();

        // Stripe's deletion event: Stripe's status follows; it has still ended at the period end.
        subscription.Status = "canceled";
        subscription.EndedAt = subscription.PeriodEnd;
        (await s.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        var deleted = (await BillingAsync(owner, team)).GetProperty("subscription");
        deleted.Str("status").Should().Be("canceled");
        deleted.GetProperty("entitled").GetBoolean().Should().BeFalse();
        deleted.GetProperty("ended").GetBoolean().Should().BeTrue();
        deleted.GetProperty("endedAt").GetDateTime().Should().Be(subscription.PeriodEnd);
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/resume", null, HttpStatusCode.Conflict))
            .Code().Should().Be("no-subscription");
    }

    /// <summary>
    /// An ended plan is bought again with a new checkout, also before Stripe's deletion event arrives: the checkout
    /// asks Stripe whether the old subscription is closed, so the new one isn't taken for a duplicate.
    /// </summary>
    [Fact]
    public async Task AnEndedPlan_IsBoughtAgain_OnceStripeHasClosedTheSubscription()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var old = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 2);
        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/cancel", null, HttpStatusCode.OK);
        var request = new { product = "chaox", tier = "team", interval = "monthly", seats = 2 };

        // Before the period end it is still a subscription: change it, or resume it.
        s.Factory.Time.SetUtcNow(old.PeriodEnd.AddMinutes(-1));
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/checkout", request, HttpStatusCode.Conflict))
            .Code().Should().Be("subscription-exists");

        // After it, while Stripe still has the subscription open, the checkout waits for Stripe to close it.
        s.Factory.Time.SetUtcNow(old.PeriodEnd.AddMinutes(1));
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/checkout", request, HttpStatusCode.Conflict))
            .Code().Should().Be("subscription-ending");
        s.Stripe.SubscriptionCheckouts.Should().ContainSingle("only the first checkout");

        // Stripe has closed it; its deletion event is late. The checkout records that and starts.
        old.Status = "canceled";
        old.EndedAt = old.PeriodEnd;
        var renewed = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 2);
        renewed.Id.Should().NotBe(old.Id);
        (await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().DuplicateSubscriptions.CountAsync()))
            .Should().Be(0, "the new subscription isn't a duplicate");
        var billing = (await BillingAsync(owner, team)).GetProperty("subscription");
        billing.Str("status").Should().Be("active");
        billing.GetProperty("entitled").GetBoolean().Should().BeTrue();
        billing.GetProperty("ended").GetBoolean().Should().BeFalse();
        billing.GetProperty("cancelAtPeriodEnd").GetBoolean().Should().BeFalse();
        BillingSetup.TierOf(await EntitlementsAsync(owner, team), "chaox").Should().Be("team");

        // The old subscription's deletion event arrives at last and changes nothing.
        (await s.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(old))).Should().Be("stale-subscription");
        (await BillingAsync(owner, team)).GetProperty("subscription").GetProperty("entitled").GetBoolean().Should().BeTrue();
    }

    /// <summary>
    /// Past due beyond the grace period and set to cancel, before the period end: not entitled, but not ended either.
    /// Paying could still restore the plan, and Resume still works.
    /// </summary>
    [Fact]
    public async Task APastDuePlan_SetToCancel_HasNotEnded_BeforeItsPeriodEnd()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        var subscription = await s.SubscribeAsync(ada, personal, "chaox", "pro");
        await ada.Client.PostJsonAsync($"/api/workspaces/{personal}/billing/cancel", null, HttpStatusCode.OK);
        subscription.Status = "past_due";
        (await s.SendEventAsync("invoice.payment_failed", BillingSetup.InvoiceObject(subscription))).Should().Be("applied");

        s.Factory.Time.Advance(TimeSpan.FromDays(8));
        s.Factory.Time.GetUtcNow().UtcDateTime.Should().BeBefore(subscription.PeriodEnd);
        var billing = (await BillingAsync(ada, personal)).GetProperty("subscription");
        billing.GetProperty("entitled").GetBoolean().Should().BeFalse("the grace period is over");
        billing.GetProperty("pastDue").GetBoolean().Should().BeTrue();
        billing.GetProperty("ended").GetBoolean().Should().BeFalse();
        billing.GetProperty("endedAt").ValueKind.Should().Be(JsonValueKind.Null);
        (await ada.Client.PostJsonAsync($"/api/workspaces/{personal}/billing/resume", null, HttpStatusCode.OK))
            .GetProperty("subscription").GetProperty("cancelAtPeriodEnd").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Seats_IncreaseNow_DecreaseAtRenewal_AndKeepTheHigherValueUntilThen()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var admin = new TestUser(s.Factory, "Admin");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, admin, "admin");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 2);

        var entitlements = await EntitlementsAsync(owner, team);
        entitlements.GetProperty("seats").GetProperty("limit").GetInt32().Should().Be(2);
        entitlements.Str("includedUsageUsd").Should().Be("20.000000", "10 USD per seat");

        // Full: inviting a Member is refused; the account center offers "Add a seat (prorated $X)".
        var carol = new TestUser(s.Factory, "Carol");
        (await owner.InviteAsync(team, carol.Email, "member", HttpStatusCode.Conflict)).Code().Should().Be("seat-limit");
        var plan = new { products = new[] { "chaox" }, interval = "monthly", seats = 3 };
        var preview = await admin.Client.PostJsonAsync($"/api/workspaces/{team}/billing/changes/preview", plan, HttpStatusCode.OK);
        preview.Str("when").Should().Be("now");
        preview.Str("amountDueNow").Should().Be("15.00", "half of one 30 USD seat in the fake Stripe");

        // Admins may add seats (prorated, invoiced at once); then the invitation goes through.
        var added = await admin.Client.ConfirmPlanAsync($"/api/workspaces/{team}/billing/changes", plan, HttpStatusCode.OK);
        added.GetProperty("subscription").GetProperty("plan").GetProperty("seats").GetInt32().Should().Be(3);
        s.Stripe.Updates.Last().Update.ProrationBehavior.Should().Be("always_invoice");
        s.Stripe.Updates.Last().Update.ErrorIfIncomplete.Should().BeTrue();
        await owner.AddMemberAsync(team, carol);

        // Admins can't remove seats; Owners can, at renewal, but not below the billable members.
        var fewer = new { products = new[] { "chaox" }, interval = "monthly", seats = 2 };
        (await admin.Client.PostJsonAsync($"/api/workspaces/{team}/billing/changes", fewer, HttpStatusCode.Forbidden)).Code().Should().Be("owner-only");
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/changes", fewer, HttpStatusCode.Conflict)).Code().Should().Be("seats-below-members");
        await owner.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{await carol.AccountIdAsync()}", new { role = "viewer" }, HttpStatusCode.OK);
        var updates = s.Stripe.Updates.Count;
        var pending = await owner.Client.ConfirmPlanAsync($"/api/workspaces/{team}/billing/changes", fewer, HttpStatusCode.OK);
        s.Stripe.Updates.Should().HaveCount(updates, "a decrease waits for renewal");
        pending.GetProperty("subscription").GetProperty("pending").GetProperty("seats").GetInt32().Should().Be(2);
        pending.GetProperty("subscription").GetProperty("pendingEffectiveAt").GetDateTime().Should().Be(subscription.PeriodEnd);
        (await EntitlementsAsync(owner, team)).GetProperty("seats").GetProperty("limit").GetInt32().Should().Be(3);

        // While a decrease waits, increases are refused.
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/changes",
            new { products = new[] { "chaox", "arxtic" }, interval = "monthly", seats = 3 }, HttpStatusCode.Conflict)).Code().Should().Be("pending-change");

        // The worker applies it shortly before the period ends, without proration, and keeps 3 seats until the end.
        (await s.RunAsync(new ApplyPendingChangesCommand())).Should().Be(0, "not yet");
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(-30));
        (await s.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);
        s.Stripe.Updates.Last().Update.ProrationBehavior.Should().Be("none");
        subscription.Items.Single().Quantity.Should().Be(2);
        var applied = await BillingAsync(owner, team);
        applied.GetProperty("subscription").GetProperty("pending").ValueKind.Should().Be(JsonValueKind.Null);
        applied.GetProperty("subscription").GetProperty("retained").GetProperty("seats").GetInt32().Should().Be(3);
        var retained = await EntitlementsAsync(owner, team);
        retained.Str("includedUsageUsd").Should().Be("30.000000", "the three seats' included usage is paid until the period ends");
        retained.GetProperty("seats").GetProperty("limit").GetInt32().Should().Be(2, "but nobody joins beyond the seats Stripe renews with");
        (await owner.InviteAsync(team, "dave@example.com", "member", HttpStatusCode.Conflict)).Code().Should().Be("seat-limit");

        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(1));
        (await EntitlementsAsync(owner, team)).Str("includedUsageUsd").Should().Be("20.000000");
        (await s.RunAsync(new RefreshTimedEntitlementsCommand())).Should().Be(1);
    }

    [Fact]
    public async Task APendingChange_AppliedAfterRenewal_IsProrated()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 3);
        await owner.Client.ConfirmPlanAsync($"/api/workspaces/{team}/billing/changes",
            new { products = new[] { "chaox" }, interval = "monthly", seats = 1 }, HttpStatusCode.OK);

        // The worker was down over the boundary; Stripe renewed with 3 seats.
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddHours(2));
        s.Stripe.Renew(subscription);
        (await s.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);

        s.Stripe.Updates.Last().Update.ProrationBehavior.Should().Be("create_prorations", "the overcharge is credited");
        (await EntitlementsAsync(owner, team)).GetProperty("seats").GetProperty("limit").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Changes_AddProduct_AllApps_Interval_Cancel_AndResume()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 2);
        string Url(string path) => $"/api/workspaces/{team}/billing/{path}";

        // Add a product: now, prorated.
        var two = await owner.Client.ConfirmPlanAsync(Url("changes"), new { products = new[] { "chaox", "arxtic" }, interval = "monthly", seats = 2 }, HttpStatusCode.OK);
        two.GetProperty("subscription").GetProperty("plan").Str("label").Should().Be("Team · Arxtic + Chaox · Monthly");
        subscription.Items.Select(i => i.Price.LookupKey).Should().BeEquivalentTo(["chaox_team_monthly", "arxtic_team_monthly"]);
        BillingSetup.TierOf(await EntitlementsAsync(owner, team), "arxtic").Should().Be("team");
        (await EntitlementsAsync(owner, team)).Str("includedUsageUsd").Should().Be("40.000000", "the pool is the sum over items");

        // Mixed changes are refused.
        (await owner.Client.PostJsonAsync(Url("changes"), new { products = new[] { "biostox" }, interval = "monthly", seats = 2 }, HttpStatusCode.BadRequest))
            .Code().Should().Be("mixed-change");

        // Switch to All Apps: replaces the product items at once.
        await owner.Client.ConfirmPlanAsync(Url("changes"), new { products = new[] { "all-apps" }, interval = "monthly", seats = 2 }, HttpStatusCode.OK);
        subscription.Items.Select(i => i.Price.LookupKey).Should().Equal("all_apps_team_monthly");
        var entitlements = await EntitlementsAsync(owner, team);
        BillingSetup.Products(entitlements).EnumerateArray().Should().OnlyContain(p => p.Str("tier") == "team");
        entitlements.Str("includedUsageUsd").Should().Be("50.000000");

        // Leaving All Apps or going Yearly to Monthly waits for renewal; Monthly to Yearly is now.
        (await owner.Client.PostJsonAsync(Url("changes/preview"), new { products = new[] { "chaox" }, interval = "monthly", seats = 2 }, HttpStatusCode.OK))
            .Str("when").Should().Be("renewal");
        var yearly = await owner.Client.ConfirmPlanAsync(Url("changes"), new { products = new[] { "all-apps" }, interval = "yearly", seats = 2 }, HttpStatusCode.OK);
        yearly.GetProperty("subscription").GetProperty("plan").Str("interval").Should().Be("yearly");
        var monthly = await owner.Client.ConfirmPlanAsync(Url("changes"), new { products = new[] { "all-apps" }, interval = "monthly", seats = 2 }, HttpStatusCode.OK);
        monthly.GetProperty("subscription").GetProperty("pending").Str("interval").Should().Be("monthly");
        var discarded = await owner.Client.DeleteAsync(Url("changes/pending"), HttpStatusCode.OK);
        discarded.GetProperty("subscription").GetProperty("pending").ValueKind.Should().Be(JsonValueKind.Null);

        // Cancel at the period end, and resume.
        var canceled = await owner.Client.PostJsonAsync(Url("cancel"), null, HttpStatusCode.OK);
        canceled.GetProperty("subscription").GetProperty("cancelAtPeriodEnd").GetBoolean().Should().BeTrue();
        subscription.CancelAtPeriodEnd.Should().BeTrue();
        (await owner.Client.PostJsonAsync(Url("changes"), new { products = new[] { "all-apps" }, interval = "yearly", seats = 3 }, HttpStatusCode.Conflict))
            .Code().Should().Be("subscription-canceling");
        (await owner.Client.GetJsonAsync(Url("upcoming-invoice"))).GetProperty("exists").GetBoolean().Should().BeFalse();
        (await owner.Client.PostJsonAsync(Url("resume"), null, HttpStatusCode.OK))
            .GetProperty("subscription").GetProperty("cancelAtPeriodEnd").GetBoolean().Should().BeFalse();
        var upcoming = await owner.Client.GetJsonAsync(Url("upcoming-invoice"));
        upcoming.GetProperty("exists").GetBoolean().Should().BeTrue();
        upcoming.Str("amountDue").Should().Be("1400.00", "2 seats of All Apps Team yearly");
    }

    [Fact]
    public async Task Invoices_AreListedNewestFirst_WithoutDrafts_AndOnlyHttpsLinks()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/billing/invoices")).GetProperty("invoices").GetArrayLength()
            .Should().Be(0, "no Stripe customer yet");

        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 2);
        var day = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        s.Stripe.InvoiceHistory[subscription.Customer] =
        [
            new("in_1", "INV-0001", "paid", 6000, 6000, 6000, "usd", day, "https://invoice.stripe.com/i/1", "https://pay.stripe.com/1.pdf"),
            new("in_2", "INV-0002", "open", 3000, 3000, 0, "usd", day.AddMonths(1), "javascript:alert(1)", null),
            new("in_3", null, "draft", 3000, 3000, 0, "usd", day.AddMonths(2), null, null),
        ];

        var invoices = (await owner.Client.GetJsonAsync($"/api/workspaces/{team}/billing/invoices")).GetProperty("invoices");
        invoices.EnumerateArray().Select(i => i.Str("number")).Should().Equal("INV-0002", "INV-0001");
        var open = invoices[0];
        open.Str("status").Should().Be("open");
        open.Str("amountDue").Should().Be("30.00");
        open.Str("amountPaid").Should().Be("0.00");
        open.GetProperty("hostedUrl").ValueKind.Should().Be(JsonValueKind.Null, "only https links reach the page");
        invoices[1].Str("total").Should().Be("60.00");
        invoices[1].Str("pdfUrl").Should().Be("https://pay.stripe.com/1.pdf");
    }

    [Fact]
    public async Task ADeclinedUpgrade_ChangesNothing()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        await s.SubscribeAsync(ada, personal, "chaox", "pro");

        s.Stripe.DeclineNextUpdate = true;
        (await ada.Client.ConfirmPlanAsync($"/api/workspaces/{personal}/billing/changes",
            new { products = new[] { "all-apps" }, interval = "monthly" }, HttpStatusCode.PaymentRequired)).Code().Should().Be("payment-failed");

        BillingSetup.TierOf(await EntitlementsAsync(ada, personal), "arxtic").Should().Be("free");
    }

    [Fact]
    public async Task Permissions_MembersAndViewersOnlyRead()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var member = new TestUser(s.Factory, "Member");
        var viewer = new TestUser(s.Factory, "Viewer");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, member);
        await owner.AddMemberAsync(team, viewer, "viewer");
        await s.SubscribeAsync(owner, team, "chaox", "team", seats: 3);
        string Url(string path) => $"/api/workspaces/{team}/billing/{path}";

        foreach (var reader in new[] { member, viewer })
        {
            var billing = await BillingAsync(reader, team);
            billing.GetProperty("subscription").GetProperty("plan").Str("label").Should().Be("Team · Chaox · Monthly");
            billing.GetProperty("permissions").EnumerateObject().Should().OnlyContain(p => !p.Value.GetBoolean());
            (await reader.Client.GetJsonAsync(Url("upcoming-invoice"), HttpStatusCode.Forbidden)).Code().Should().Be("insufficient-role");
            (await reader.Client.GetJsonAsync(Url("invoices"), HttpStatusCode.Forbidden)).Code().Should().Be("insufficient-role");
            (await reader.Client.PostJsonAsync(Url("changes"), new { products = new[] { "chaox" }, interval = "monthly", seats = 4 }, HttpStatusCode.Forbidden))
                .Code().Should().Be("insufficient-role");
            (await reader.Client.PostJsonAsync(Url("cancel"), null, HttpStatusCode.Forbidden)).Code().Should().Be("owner-only");
            (await reader.Client.PostJsonAsync(Url("portal"), null, HttpStatusCode.Forbidden)).Code().Should().Be("owner-only");
            (await reader.Client.PostJsonAsync(Url("credit"), new { pack = "credit_pack_10" }, HttpStatusCode.Forbidden)).Code().Should().Be("insufficient-role");
            (await reader.Client.PutAsync(Url("on-demand"), System.Net.Http.Json.JsonContent.Create(new { enabled = true, spendLimitUsd = 5 })))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        var portal = await owner.Client.PostJsonAsync(Url("portal"), null, HttpStatusCode.OK);
        portal.Str("url").Should().StartWith("https://billing.stripe.test/p/cus_").And.Contain(Uri.EscapeDataString($"/w/{team}/billing"));

        // A team with a subscription that isn't ending can't be deleted.
        (await owner.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.Conflict)).Code().Should().Be("subscription-active");
        await owner.Client.PostJsonAsync(Url("cancel"), null, HttpStatusCode.OK);
        await owner.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Credit_IsForEveryPlan_AndIsAddedOnceWhenPaid()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        string Url(string path) => $"/api/workspaces/{personal}/billing/{path}";

        (await BillingAsync(ada, personal)).GetProperty("permissions").GetProperty("canBuyCredit").GetBoolean().Should().BeTrue("Free buys credit too");
        (await ada.Client.PostJsonAsync(Url("credit"), new { pack = "credit_pack_7" }, HttpStatusCode.BadRequest)).Code().Should().Be("invalid-credit-pack");

        var checkout = await ada.Client.PostJsonAsync(Url("credit"), new { pack = "credit_pack_50" }, HttpStatusCode.OK);
        var sessionId = FakeStripe.SessionIdFrom(checkout.Str("url"));
        s.Stripe.PaymentCheckouts[sessionId].PriceId.Should().Be("price_credit_pack_50");
        s.Stripe.PaymentCheckouts[sessionId].SuccessUrl.Should().EndWith("?credit=success");
        var session = new { id = sessionId, @object = "checkout.session", mode = "payment", client_reference_id = personal };

        // Not paid yet (a delayed payment method): no credit.
        s.Stripe.CompletePaymentCheckout(sessionId, "unpaid");
        (await s.SendEventAsync("checkout.session.completed", session)).Should().Be("not-paid");
        s.Stripe.CompletePaymentCheckout(sessionId);
        (await s.SendEventAsync("checkout.session.async_payment_succeeded", session, "evt_paid")).Should().Be("credit-added");
        (await s.SendEventAsync("checkout.session.async_payment_succeeded", session, "evt_paid")).Should().Be("duplicate");
        (await s.SendEventAsync("checkout.session.completed", session)).Should().Be("already-credited", "a session is credited once");

        (await BillingAsync(ada, personal)).Str("creditUsd").Should().Be("50.000000");
        var grant = await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().CreditGrants.SingleAsync());
        grant.SourceReference.Should().Be(sessionId);
        grant.GrantedByAccountId.Should().Be(await ada.AccountIdAsync());
    }

    [Fact]
    public async Task OnDemand_BillsUsagePastThePool_UpToTheSpendLimit_AndReportsItToTheMeter()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        var chaox = s.Factory.ClientFor(TestTokens.Service("chaox-service"));
        string Url(string path) => $"/api/workspaces/{personal}/billing/{path}";
        object Usage(decimal seconds, string key) => new
        {
            workspaceId = personal, product = "chaox", accountSub = ada.Sub, meter = "cloud_cpu_seconds", quantity = seconds, idempotencyKey = key
        };

        (await ada.Client.PutAsync(Url("on-demand"), System.Net.Http.Json.JsonContent.Create(new { enabled = true, spendLimitUsd = 2 })))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "Free can't turn on on-demand usage");
        var subscription = await s.SubscribeAsync(ada, personal, "chaox", "pro");
        var response = await ada.Client.PutAsync(Url("on-demand"), System.Net.Http.Json.JsonContent.Create(new { enabled = true, spendLimitUsd = 2 }));
        var billing = await ApiExtensions.ReadAsync(response, HttpStatusCode.OK);
        billing.GetProperty("onDemand").GetProperty("enabled").GetBoolean().Should().BeTrue();
        billing.GetProperty("onDemand").Str("spendLimitUsd").Should().Be("2.000000");
        subscription.Items.Should().Contain(i => i.Price.LookupKey == "on_demand_usage" && i.Price.Metered, "the metered price is attached");

        // 15 USD of included usage (Pro 10 + Free Personal 5) at 0.00005 USD per second: 300,000 seconds.
        await chaox.UseAsync(Usage(300_000, "included"));
        // 1.50 USD past the pool, within the 2 USD limit.
        var held = await chaox.PostJsonAsync("/v1/usage/reservations", Usage(30_000, "r1"), HttpStatusCode.Created);
        await chaox.PostJsonAsync($"/v1/usage/reservations/{held.Str("reservationId")}/commit", new { quantity = 30_000.3m }, HttpStatusCode.OK);
        var pool = (await ada.Client.GetJsonAsync($"/api/workspaces/{personal}/usage")).GetProperty("pool");
        pool.Str("onDemandBilledUsd").Should().Be("1.500015");
        pool.Str("spendLimitUsd").Should().Be("2.000000");
        pool.Str("availableUsd").Should().Be("0.499985");
        // Past the spend limit: blocked.
        (await chaox.PostJsonAsync("/v1/usage/reservations", Usage(20_000, "r2"), HttpStatusCode.PaymentRequired)).Code().Should().Be("usage-limit");

        // The worker reports whole cents to the meter, once.
        (await s.RunAsync(new ReportOnDemandUsageCommand())).Should().Be(1);
        (await s.RunAsync(new ReportOnDemandUsageCommand())).Should().Be(0);
        var reported = s.Stripe.MeterEvents.Should().ContainSingle().Subject;
        reported.Value.Should().Be(150);
        reported.Customer.Should().Be(subscription.Customer);
        reported.Identifier.Should().StartWith($"od_{personal}_").And.EndWith("_150");
        reported.Timestamp.Should().BeOnOrBefore(subscription.PeriodEnd);

        // More usage, and Stripe is down for a while: retried with backoff, never duplicated.
        await chaox.UseAsync(Usage(8_000, "late"));
        s.Stripe.FailMeterEvents = 1;
        (await s.RunAsync(new ReportOnDemandUsageCommand())).Should().Be(0);
        (await s.RunAsync(new ReportOnDemandUsageCommand())).Should().Be(0, "waiting for the backoff");
        s.Factory.Time.Advance(TimeSpan.FromMinutes(1));
        (await s.RunAsync(new ReportOnDemandUsageCommand())).Should().Be(1);
        s.Stripe.MeterEvents.Select(e => e.Value).Should().Equal(150, 40);

        // Usage past the spend limit is recorded but not billed.
        var after = (await ada.Client.GetJsonAsync($"/api/workspaces/{personal}/usage")).GetProperty("pool");
        after.Str("onDemandBilledUsd").Should().Be("1.900015");

        // At the period end, the meter's total is compared with the ledger.
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddHours(3));
        (await s.RunAsync(new ReconcileOnDemandCommand())).Should().Be(1);
        var period = await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().OnDemandPeriods.SingleAsync());
        period.MeterCents.Should().Be(190);
        period.QueuedCents.Should().Be(190);
        var backlog = await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new GetOutboxBacklogQuery()));
        backlog.Single(b => b.Outbox == Outboxes.OnDemandReconciliation).Mismatched.Should().Be(0);

        // Stripe's meter disagrees with the ledger: the mismatch is counted for 31 days.
        await s.Factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var row = await db.OnDemandPeriods.SingleAsync();
            row.Reconcile(195, s.Factory.Time.GetUtcNow().UtcDateTime);
            await db.SaveChangesAsync();
            return true;
        });
        backlog = await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new GetOutboxBacklogQuery()));
        backlog.Single(b => b.Outbox == Outboxes.OnDemandReconciliation).Mismatched.Should().Be(1);
        s.Factory.Time.Advance(TimeSpan.FromDays(32));
        backlog = await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new GetOutboxBacklogQuery()));
        backlog.Single(b => b.Outbox == Outboxes.OnDemandReconciliation).Mismatched.Should().Be(0);
    }

    [Fact]
    public async Task ClaimRevision_GrowsWithSharedFieldsAndEntitlements_Only()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var bob = new TestUser(s.Factory, "Bob");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        Task<long> RevisionAsync() => s.Factory.WithScopeAsync(sp =>
            sp.GetRequiredService<AccountsDbContext>().Workspaces.Where(w => w.Id == team).Select(w => w.ClaimRevision).SingleAsync());
        async Task<long> ClaimVAsync()
        {
            var claim = await s.Factory.WithScopeAsync(sp =>
                sp.GetRequiredService<Accounts.Application.ClaimSync.WorkspacesClaimBuilder>().BuildAsync(
                    sp.GetRequiredService<AccountsDbContext>().Workspaces.Where(w => w.Id == team)
                        .SelectMany(w => w.Members).Where(m => m.Role == Accounts.Domain.Workspaces.WorkspaceRole.Owner)
                        .Select(m => m.AccountId).First(), CancellationToken.None));
            return claim.Single(c => c.Id == team).V;
        }

        (await RevisionAsync()).Should().Be(1);
        await owner.Client.PatchJsonAsync($"/api/workspaces/{team}", new { name = "Acme Inc" }, HttpStatusCode.OK);
        (await RevisionAsync()).Should().Be(2);
        await owner.ChangeHandleAsync(team, "acme-inc");
        (await RevisionAsync()).Should().Be(3);

        // Membership and roles aren't shared fields.
        await owner.AddMemberAsync(team, bob);
        await owner.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{await bob.AccountIdAsync()}", new { role = "admin" }, HttpStatusCode.OK);
        (await RevisionAsync()).Should().Be(3);

        // Entitlements from Stripe count; a replayed event changes nothing.
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 2);
        var afterCheckout = await RevisionAsync();
        afterCheckout.Should().BeGreaterThan(3);
        (await s.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        (await RevisionAsync()).Should().Be(afterCheckout, "nothing changed in Stripe");
        await owner.Client.ConfirmPlanAsync($"/api/workspaces/{team}/billing/changes",
            new { products = new[] { "chaox", "arxtic" }, interval = "monthly", seats = 2 }, HttpStatusCode.OK);
        var afterChange = await RevisionAsync();
        afterChange.Should().BeGreaterThan(afterCheckout);
        (await ClaimVAsync()).Should().Be(afterChange);
    }

    [Fact]
    public async Task BillingOff_EverythingIsFree_AndTheEndpointsSaySo()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada");
        var personal = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");

        (await factory.CreateClient().GetJsonAsync("/api/config")).GetProperty("settings").GetProperty("billing").GetBoolean().Should().BeFalse();
        var billing = await ada.Client.GetJsonAsync($"/api/workspaces/{personal}/billing");
        billing.GetProperty("enabled").GetBoolean().Should().BeFalse();
        billing.GetProperty("permissions").GetProperty("canManage").GetBoolean().Should().BeFalse();
        (await ada.Client.PostJsonAsync($"/api/workspaces/{personal}/billing/checkout",
            new { product = "chaox", tier = "pro", interval = "monthly" }, HttpStatusCode.Conflict)).Code().Should().Be("billing-disabled");
        (await ada.Client.GetJsonAsync("/api/billing/pricing")).GetProperty("enabled").GetBoolean().Should().BeFalse();
        (await factory.CreateClient().PostAsync("/api/stripe/webhook", new StringContent("{}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Readiness_FailsWhileALookupKeyIsMissing()
    {
        await using var s = BillingSetup.Create(new() { ["App:Environment"] = "Production", ["App:PublicUrl"] = "https://account.example.com" });
        s.Stripe.Prices.TryRemove("chaox_pro_yearly", out _);

        var response = await s.Factory.CreateClient().GetAsync("/health/ready");
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).Should().Be("Unhealthy", "details go to the log");
    }

    [Fact]
    public async Task Readiness_IsDegradedInDevelopment_AndHealthyWhenComplete()
    {
        await using var s = BillingSetup.Create();
        s.Stripe.Prices.TryRemove("credit_pack_10", out _);

        (await s.Factory.CreateClient().GetStringAsync("/health/ready")).Should().Be("Degraded");

        await using var complete = BillingSetup.Create();
        (await complete.Factory.CreateClient().GetStringAsync("/health/ready")).Should().Be("Healthy");
    }
}
