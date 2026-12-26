using System.Net;
using System.Text.Json;
using Accounts.Application.Billing;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

/// <summary>
/// The Stripe customer's billing name and email follow the workspace (renames, ownership, the Owner's own email and
/// name) unless the customer set their own, and the Billing page shows them.
/// </summary>
public class BillingCustomerTests
{
    private static async Task<JsonElement> CustomerAsync(TestUser user, string workspace) =>
        (await user.Client.GetJsonAsync($"/api/workspaces/{workspace}/billing/invoices")).GetProperty("customer");

    private static Task<int> QueuedAsync(BillingSetup s) =>
        s.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().BillingCustomerUpdates.CountAsync());

    [Fact]
    public async Task TheBillingNameAndEmail_FollowRenamesAndOwnership_UntilTheCustomerSetsTheirOwn()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var bob = new TestUser(s.Factory, "Bob");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, bob);
        // Without a customer there is nothing to keep in step.
        await owner.Client.PatchJsonAsync($"/api/workspaces/{team}", new { name = "Acme Co" }, HttpStatusCode.OK);
        (await QueuedAsync(s)).Should().Be(0);

        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team");
        var customer = subscription.Customer;
        s.Stripe.CustomerDetails[customer].Should().Be(("Acme Co", "owner@example.com"));
        var shown = await CustomerAsync(owner, team);
        shown.Str("name").Should().Be("Acme Co");
        shown.Str("email").Should().Be("owner@example.com");

        // A rename, then a transfer: the new name, and the new Owner gets the invoices.
        await owner.Client.PatchJsonAsync($"/api/workspaces/{team}", new { name = "Acme Labs" }, HttpStatusCode.OK);
        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/transfer-ownership",
            new { accountId = await bob.AccountIdAsync() }, HttpStatusCode.OK);
        (await s.RunAsync(new SyncBillingCustomersCommand())).Should().Be(2);
        s.Stripe.CustomerDetails[customer].Should().Be(("Acme Labs", "bob@example.com"));
        (await QueuedAsync(s)).Should().Be(0);

        // Bob's email changes at the identity provider: his invoices follow it.
        await new TestUser(s.Factory, "Bob", email: "robert@example.com").MeAsync();
        (await s.RunAsync(new SyncBillingCustomersCommand())).Should().Be(1);
        s.Stripe.CustomerDetails[customer].Should().Be(("Acme Labs", "robert@example.com"));

        // The customer sets their own name and email in the customer portal: those stay.
        s.Stripe.CustomerDetails[customer] = ("Acme Labs GmbH", "billing@acme.test");
        await bob.Client.PatchJsonAsync($"/api/workspaces/{team}", new { name = "Acme Two" }, HttpStatusCode.OK);
        await bob.Client.PostJsonAsync($"/api/workspaces/{team}/transfer-ownership",
            new { accountId = await owner.AccountIdAsync() }, HttpStatusCode.OK);
        (await s.RunAsync(new SyncBillingCustomersCommand())).Should().Be(0);
        s.Stripe.CustomerDetails[customer].Should().Be(("Acme Labs GmbH", "billing@acme.test"));
        shown = await CustomerAsync(owner, team);
        shown.Str("name").Should().Be("Acme Labs GmbH");
        shown.Str("email").Should().Be("billing@acme.test");
        (await QueuedAsync(s)).Should().Be(0);
    }

    [Fact]
    public async Task APersonalWorkspacesCustomer_FollowsThePerson_AndAFailedUpdateIsRetried()
    {
        await using var s = BillingSetup.Create();
        var ada = new TestUser(s.Factory, "Ada");
        var personal = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var customer = (await s.SubscribeAsync(ada, personal, "chaox", "pro")).Customer;
        s.Stripe.CustomerDetails[customer].Should().Be(("Ada", "ada@example.com"));

        // A new name and email at the identity provider.
        await s.Factory.ClientFor(TestTokens.User(ada.Sub, "ada.lovelace@example.com", true, "Ada Lovelace", "ada"))
            .GetJsonAsync("/api/me");
        s.Stripe.FailNextCustomerUpdates = 1;
        (await s.RunAsync(new SyncBillingCustomersCommand())).Should().Be(1, "one of the two updates failed");
        (await QueuedAsync(s)).Should().Be(1);
        (await s.RunAsync(new SyncBillingCustomersCommand())).Should().Be(0, "waiting for the backoff");

        s.Factory.Time.Advance(TimeSpan.FromMinutes(5));
        (await s.RunAsync(new SyncBillingCustomersCommand())).Should().Be(1);
        s.Stripe.CustomerDetails[customer].Should().Be(("Ada Lovelace", "ada.lovelace@example.com"));
        (await QueuedAsync(s)).Should().Be(0);
    }

    [Fact]
    public async Task WhenTheBillingOwnerLeaves_TheLongestServingOwnerGetsTheInvoices()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "Owner");
        var bob = new TestUser(s.Factory, "Bob");
        var cleo = new TestUser(s.Factory, "Cleo");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, bob);
        s.Factory.Time.Advance(TimeSpan.FromMinutes(1));
        await owner.AddMemberAsync(team, cleo);
        foreach (var other in new[] { cleo, bob })
            await owner.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{await other.AccountIdAsync()}", new { role = "owner" },
                HttpStatusCode.OK);
        var customer = (await s.SubscribeAsync(owner, team, "chaox", "team")).Customer;

        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/leave", null, HttpStatusCode.NoContent);
        (await s.RunAsync(new SyncBillingCustomersCommand())).Should().Be(1);
        s.Stripe.CustomerDetails[customer].Email.Should().Be("bob@example.com");
    }
}
