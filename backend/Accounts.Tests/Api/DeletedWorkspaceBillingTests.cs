using System.Net;
using Accounts.Application.Billing;
using Accounts.Domain.Billing;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

/// <summary>
/// Nothing is bought for a deleted workspace: deleting closes its open checkouts, a checkout paid meanwhile stops the
/// deletion, and a subscription or credit pack that still arrives afterwards is refunded; a subscription it keeps
/// (already ending) never renews.
/// </summary>
public class DeletedWorkspaceBillingTests
{
    private static async Task<string> PersonalAsync(TestUser user) => (await user.MeAsync()).GetProperty("workspaces")[0].Str("id");

    private static Task<WorkspaceBilling?> BillingRowAsync(BillingSetup s, string workspace) =>
        s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().WorkspaceBillings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.WorkspaceId == workspace));

    private static async Task<string> CheckoutAsync(TestUser owner, string workspace, string tier) =>
        FakeStripe.SessionIdFrom((await owner.Client.PostJsonAsync($"/api/workspaces/{workspace}/billing/checkout",
            new { product = "chaox", tier, interval = "monthly" }, HttpStatusCode.OK)).Str("url"));

    private static Task<System.Text.Json.JsonElement> DeleteAccountAsync(TestUser user, HttpStatusCode expected) =>
        user.Client.PostJsonAsync("/api/account/delete", new { confirmation = user.Email }, expected);

    [Fact]
    public async Task DeletingATeam_ExpiresItsOpenCheckouts_SoNothingCanBePaidAfterwards()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var plan = await CheckoutAsync(owner, team, "team");
        // A checkout of the same customer that the billing row doesn't record (another tab, a credit pack).
        var customer = (await BillingRowAsync(s, team))!.StripeCustomerId!;
        var other = await s.Stripe.CreateSubscriptionCheckoutAsync(new SubscriptionCheckout(customer, team,
            [new CheckoutLine("price_all_apps_team_monthly", 1)], "https://x", "https://x", false, "other", DateTime.UtcNow.AddHours(1)), default);

        await owner.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);

        s.Stripe.ExpiredSessions.Should().BeEquivalentTo([plan, other.Id]);
        FluentActions.Invoking(() => s.Stripe.CompleteSubscriptionCheckout(plan)).Should().Throw<InvalidOperationException>();
        (await BillingRowAsync(s, team))!.CheckoutSessionId.Should().BeNull();
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/checkout",
            new { product = "chaox", tier = "team", interval = "monthly" }, HttpStatusCode.NotFound)).Code().Should().Be("workspace-not-found");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(45)]
    public async Task ACheckoutPaidJustBefore_StopsTheDeletion_SoThePersonSeesTheirNewPlan(int minutes)
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var session = await CheckoutAsync(owner, team, "team");
        var subscription = s.Stripe.CompleteSubscriptionCheckout(session); // paid; the webhook hasn't arrived yet
        s.Factory.Time.Advance(TimeSpan.FromMinutes(minutes));
        using var signedIn = owner.SignedInAt(s.Factory.Time.GetUtcNow());

        (await signedIn.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.Conflict)).Code().Should().Be("checkout-completed");
        (await owner.MeAsync()).GetProperty("workspaces").EnumerateArray().Select(w => w.Str("id")).Should().Contain(team);

        (await s.SendEventAsync("customer.subscription.created", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        (await signedIn.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.Conflict)).Code().Should().Be("subscription-active");
    }

    [Fact]
    public async Task ASubscriptionThatStartsAfterTheDeletion_IsRefundedAndCancelled_AndNeverRecorded()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await CheckoutAsync(owner, team, "team");
        var customer = (await BillingRowAsync(s, team))!.StripeCustomerId!;
        await owner.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);

        // A subscription for the deleted team's customer all the same (a session the deletion couldn't see).
        var started = await s.Stripe.CreateSubscriptionCheckoutAsync(new SubscriptionCheckout(customer, team,
            [new CheckoutLine("price_chaox_team_monthly", 1)], "https://x", "https://x", false, "late", DateTime.UtcNow.AddHours(1)), default);
        var late = s.Stripe.CompleteSubscriptionCheckout(started.Id);
        s.Stripe.FailNextRefunds = 1;
        (await s.SendEventAsync("customer.subscription.created", BillingSetup.SubscriptionObject(late))).Should().Be("deleted-workspace-pending");
        late.Status.Should().Be("active", "the refund failed, so it isn't cancelled yet");

        s.Factory.Time.Advance(TimeSpan.FromHours(1));
        (await s.RunAsync(new ResolveDuplicateSubscriptionsCommand())).Should().Be(1);
        late.Status.Should().Be("canceled");
        s.Stripe.RefundedSubscriptions.Should().Equal(late.Id);
        s.Stripe.RefundReasons[late.Id].Should().Be("requested_by_customer");
        var recorded = await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().DuplicateSubscriptions
            .AsNoTracking().SingleAsync(d => d.SubscriptionId == late.Id));
        recorded.Reason.Should().Be(UnwantedSubscriptionReason.DeletedWorkspace);

        // Its other events change nothing, and the deleted team's billing row never had it.
        (await s.SendEventAsync("checkout.session.completed", new Dictionary<string, object?>
        {
            ["id"] = started.Id, ["object"] = "checkout.session", ["mode"] = "subscription", ["client_reference_id"] = team,
            ["customer"] = customer, ["subscription"] = late.Id
        })).Should().Be("deleted-workspace");
        (await s.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(late))).Should().Be("deleted-workspace");
        var billing = await BillingRowAsync(s, team);
        billing!.StripeSubscriptionId.Should().BeNull();
        billing.Status.Should().Be(SubscriptionStatus.None);
    }

    [Fact]
    public async Task ACreditPackPaidAfterTheDeletion_IsRefunded_InsteadOfAdded()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team");
        var open = FakeStripe.SessionIdFrom((await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/credit",
            new { pack = "credit_pack_10" }, HttpStatusCode.OK)).Str("url"));
        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/cancel", null, HttpStatusCode.OK);

        await owner.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);
        s.Stripe.ExpiredSessions.Should().Contain(open, "the credit pack's open checkout closes too");

        // A credit pack paid all the same (a session the deletion couldn't see).
        var url = await s.Stripe.CreatePaymentCheckoutAsync(new PaymentCheckout(subscription.Customer, team, "price_credit_pack_10",
            new Dictionary<string, string> { ["workspace_id"] = team, ["credit_pack"] = "credit_pack_10", ["credit_micros"] = "10000000" },
            "https://x", "https://x", false), default);
        var session = FakeStripe.SessionIdFrom(url);
        var charge = s.Stripe.CompletePaymentCheckout(session);
        var completed = new { id = session, @object = "checkout.session", mode = "payment", client_reference_id = team };
        (await s.SendEventAsync("checkout.session.completed", completed, "evt_late_credit")).Should().Be("refunded-deleted-workspace");
        (await s.SendEventAsync("checkout.session.completed", completed, "evt_late_credit")).Should().Be("duplicate");
        s.Stripe.CheckoutRefunds.Should().Equal((session, charge.PaymentIntentId!));

        // Stripe then reports the refund: there is no credit to take back.
        (await s.SendEventAsync("charge.refunded", new { id = charge.Id, @object = "charge" })).Should().Be("deleted-workspace");
        var credit = await s.Factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            return (await db.Ledgers.AsNoTracking().SingleAsync(l => l.WorkspaceId == team)).CreditMicros;
        });
        credit.Should().Be(0);
    }

    [Fact]
    public async Task ADeletedTeamsSubscription_NeverRenews_EvenWhenResumed()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team");
        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/cancel", null, HttpStatusCode.OK);
        await owner.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);

        // Resumed in Stripe after the deletion (a customer portal page left open): it is set to end again.
        subscription.CancelAtPeriodEnd = false;
        (await s.SendEventAsync("customer.subscription.updated", BillingSetup.SubscriptionObject(subscription)))
            .Should().Be("deleted-workspace-ending");
        subscription.CancelAtPeriodEnd.Should().BeTrue();
        (await BillingRowAsync(s, team))!.CancelAtPeriodEnd.Should().BeTrue();

        // Resumed while the team was being deleted, and recorded before the deletion: the billing worker finds it.
        subscription.CancelAtPeriodEnd = false;
        await s.Factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var billing = await db.WorkspaceBillings.SingleAsync(b => b.WorkspaceId == team);
            sp.GetRequiredService<SubscriptionSync>().Apply(billing, (await s.Stripe.GetSubscriptionAsync(subscription.Id, default))!);
            await db.SaveChangesAsync();
        });
        (await BillingRowAsync(s, team))!.CancelAtPeriodEnd.Should().BeFalse();
        (await s.RunAsync(new SettleDeletedWorkspacesCommand())).Should().Be(1);
        subscription.CancelAtPeriodEnd.Should().BeTrue();
        (await BillingRowAsync(s, team))!.CancelAtPeriodEnd.Should().BeTrue();
        (await s.RunAsync(new SettleDeletedWorkspacesCommand())).Should().Be(0);

        // Its end is recorded as usual.
        subscription.Status = "canceled";
        (await s.SendEventAsync("customer.subscription.deleted", BillingSetup.SubscriptionObject(subscription))).Should().Be("applied");
        (await BillingRowAsync(s, team))!.Status.Should().Be(SubscriptionStatus.Canceled);
    }

    [Fact]
    public async Task DeletingAnAccount_ExpiresTheCheckoutsOfTheWorkspacesItDeletes()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = await PersonalAsync(ada);
        var session = await CheckoutAsync(ada, personal, "pro");
        s.Stripe.CompleteSubscriptionCheckout(session);
        (await DeleteAccountAsync(ada, HttpStatusCode.Conflict)).Code().Should().Be("checkout-completed");

        var bob = new TestUser(s.Factory, "Bob");
        var bobs = await PersonalAsync(bob);
        var open = await CheckoutAsync(bob, bobs, "pro");
        await DeleteAccountAsync(bob, HttpStatusCode.NoContent);
        s.Stripe.ExpiredSessions.Should().Equal(open);
    }

    [Fact]
    public async Task ADeletedTeamsCustomer_IsDeleted_OnceItsSubscriptionEndedAndNothingIsOwed()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team");
        var customer = subscription.Customer;
        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/billing/cancel", null, HttpStatusCode.OK);
        await owner.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);
        var step = new DeleteCustomersOfDeletedWorkspacesCommand();

        // Within 30 days of the deletion nothing is looked at.
        (await s.RunAsync(step)).Should().Be(0);
        (await BillingRowAsync(s, team))!.CustomerCheckAt.Should().BeNull();

        // Its subscription still runs until its period end: deleting the customer would cancel it at once.
        s.Factory.Time.Advance(TimeSpan.FromDays(30) + TimeSpan.FromHours(1));
        (await s.RunAsync(step)).Should().Be(0);
        (await BillingRowAsync(s, team))!.CustomerCheckAt.Should().Be(subscription.PeriodEnd.AddDays(1));

        // It ended, and the webhook that said so was lost: Stripe is asked, and the customer stays 30 more days.
        subscription.Status = "canceled";
        subscription.EndedAt = subscription.PeriodEnd;
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddDays(1));
        (await s.RunAsync(step)).Should().Be(0);
        var billing = await BillingRowAsync(s, team);
        billing!.Status.Should().Be(SubscriptionStatus.Canceled);
        billing.CustomerCheckAt.Should().Be(subscription.PeriodEnd.AddDays(30));

        // An open invoice holds it a week at a time.
        var day = subscription.PeriodEnd;
        s.Stripe.InvoiceHistory[customer] = [new("in_1", "INV-0001", "open", 500, 500, 0, "usd", day, null, null)];
        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddDays(30));
        (await s.RunAsync(step)).Should().Be(0);
        (await BillingRowAsync(s, team))!.CustomerCheckAt.Should().Be(subscription.PeriodEnd.AddDays(37));
        s.Stripe.DeletedCustomers.Should().BeEmpty();

        s.Stripe.InvoiceHistory[customer] = [new("in_1", "INV-0001", "paid", 500, 500, 500, "usd", day, null, null)];
        s.Factory.Time.Advance(TimeSpan.FromDays(7));
        (await s.RunAsync(step)).Should().Be(1);
        s.Stripe.DeletedCustomers.Should().Equal(customer);
        billing = await BillingRowAsync(s, team);
        billing!.CustomerDeletedAt.Should().Be(s.Factory.Time.GetUtcNow().UtcDateTime);
        billing.CustomerCheckAt.Should().BeNull();
        billing.StripeCustomerId.Should().Be(customer, "late events for the customer still find the workspace");

        (await s.RunAsync(step)).Should().Be(0);
        s.Stripe.DeletedCustomers.Should().HaveCount(1);
    }

    [Fact]
    public async Task ADeletedAccountsCustomer_IsDeleted_After30Days_UnlessARefundIsStillDue()
    {
        await using var s = BillingSetup.Create();
        // Ada only started a checkout: a customer with her name and email, and no subscription.
        var ada = new TestUser(s.Factory, "Ada");
        var adas = await PersonalAsync(ada);
        await CheckoutAsync(ada, adas, "pro");
        var adasCustomer = (await BillingRowAsync(s, adas))!.StripeCustomerId!;
        // Bob's deleted Team has a subscription that started after the deletion and isn't refunded yet.
        var bob = new TestUser(s.Factory, "Bob");
        var team = (await bob.CreateTeamAsync("Acme", "acme")).Str("id");
        await CheckoutAsync(bob, team, "team");
        var teamCustomer = (await BillingRowAsync(s, team))!.StripeCustomerId!;
        // Carol's workspaces stay: her customer is never touched.
        var carol = new TestUser(s.Factory, "Carol");
        var carols = await PersonalAsync(carol);
        await CheckoutAsync(carol, carols, "pro");

        await DeleteAccountAsync(ada, HttpStatusCode.NoContent);
        await bob.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);
        var started = await s.Stripe.CreateSubscriptionCheckoutAsync(new SubscriptionCheckout(teamCustomer, team,
            [new CheckoutLine("price_chaox_team_monthly", 1)], "https://x", "https://x", false, "late", DateTime.UtcNow.AddHours(1)), default);
        var late = s.Stripe.CompleteSubscriptionCheckout(started.Id);
        s.Stripe.FailNextRefunds = 1;
        (await s.SendEventAsync("customer.subscription.created", BillingSetup.SubscriptionObject(late))).Should().Be("deleted-workspace-pending");

        s.Factory.Time.Advance(TimeSpan.FromDays(31));
        (await s.RunAsync(new DeleteCustomersOfDeletedWorkspacesCommand())).Should().Be(1);
        s.Stripe.DeletedCustomers.Should().Equal(adasCustomer);
        (await BillingRowAsync(s, team))!.CustomerCheckAt.Should().Be(s.Factory.Time.GetUtcNow().UtcDateTime.AddDays(1));

        // Refunded and cancelled: then it goes too.
        s.Factory.Time.Advance(TimeSpan.FromDays(1));
        (await s.RunAsync(new ResolveDuplicateSubscriptionsCommand())).Should().Be(1);
        (await s.RunAsync(new DeleteCustomersOfDeletedWorkspacesCommand())).Should().Be(1);
        s.Stripe.DeletedCustomers.Should().Equal(adasCustomer, teamCustomer);
        (await BillingRowAsync(s, carols))!.CustomerDeletedAt.Should().BeNull();
    }

    [Fact]
    public async Task ACustomerAlreadyDeletedInStripe_IsOnlyRecorded()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var adas = await PersonalAsync(ada);
        await CheckoutAsync(ada, adas, "pro");
        var customer = (await BillingRowAsync(s, adas))!.StripeCustomerId!;
        await DeleteAccountAsync(ada, HttpStatusCode.NoContent);
        s.Stripe.Customers.TryRemove(customer, out _); // deleted in Stripe's dashboard

        s.Factory.Time.Advance(TimeSpan.FromDays(31));
        (await s.RunAsync(new DeleteCustomersOfDeletedWorkspacesCommand())).Should().Be(1);
        s.Stripe.DeletedCustomers.Should().BeEmpty();
        (await BillingRowAsync(s, adas))!.CustomerDeletedAt.Should().NotBeNull();
    }
}
