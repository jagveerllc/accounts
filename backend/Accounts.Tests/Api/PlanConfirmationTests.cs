using System.Net;
using Accounts.Tests.TestSupport;
using FluentAssertions;

namespace Accounts.Tests.Api;

public class PlanConfirmationTests
{
    private static object Seats(int seats, string? revision = null, string interval = "monthly") =>
        new { products = new[] { "chaox" }, seats, interval, previewRevision = revision };

    [Fact]
    public async Task Another_owner_cannot_turn_a_previewed_increase_into_a_reduction_or_clear_an_intervening_change()
    {
        await using var s = BillingSetup.Create();
        var first = new TestUser(s.Factory, "First");
        var second = new TestUser(s.Factory, "Second");
        var team = (await first.CreateTeamAsync("Acme")).Str("id");
        await first.AddMemberAsync(team, second, "owner");
        await s.SubscribeAsync(first, team, "chaox", "team", seats: 10);
        var url = $"/api/workspaces/{team}/billing/changes";

        var before = await first.Client.PostJsonAsync(url + "/preview", Seats(12), HttpStatusCode.OK);
        await second.Client.ConfirmPlanAsync(url, Seats(20), HttpStatusCode.OK);
        (await first.Client.PostJsonAsync(url, Seats(12, before.Str("previewRevision")), HttpStatusCode.Conflict))
            .Code().Should().Be("stale-preview");

        var unchanged = await first.Client.PostJsonAsync(url + "/preview", Seats(20), HttpStatusCode.OK);
        await second.Client.ConfirmPlanAsync(url, Seats(15), HttpStatusCode.OK);
        (await first.Client.PostJsonAsync(url, Seats(20, unchanged.Str("previewRevision")), HttpStatusCode.Conflict))
            .Code().Should().Be("stale-preview");
        var billing = await first.Client.GetJsonAsync($"/api/workspaces/{team}/billing");
        billing.GetProperty("subscription").GetProperty("pending").GetProperty("seats").GetInt32().Should().Be(15);
    }

    [Fact]
    public async Task Confirming_requires_a_fresh_quote_for_this_plan_and_amount()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "First");
        var team = (await owner.CreateTeamAsync("Acme")).Str("id");
        await s.SubscribeAsync(owner, team, "chaox", "team", seats: 1);
        var url = $"/api/workspaces/{team}/billing/changes";
        var before = await owner.Client.PostJsonAsync(url + "/preview", Seats(2), HttpStatusCode.OK);
        var revision = before.Str("previewRevision");
        async Task Refused(object body) =>
            (await owner.Client.PostJsonAsync(url, body, HttpStatusCode.Conflict)).Code().Should().Be("stale-preview");

        await Refused(Seats(2));
        await Refused(Seats(3, revision));
        s.Stripe.AdjustPreview = q => q with { AmountDueCents = q.AmountDueCents - 500 };
        await Refused(Seats(2, revision));
        s.Stripe.AdjustPreview = null;
        s.Factory.Time.Advance(TimeSpan.FromMinutes(11));
        await Refused(Seats(2, revision));
        s.Stripe.Updates.Should().BeEmpty();
    }

    [Fact]
    public async Task An_interval_reset_includes_the_annual_line_credit_and_discount_at_the_previewed_instant()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "First");
        var team = (await owner.CreateTeamAsync("Acme")).Str("id");
        await s.SubscribeAsync(owner, team, "chaox", "team", seats: 1);
        var url = $"/api/workspaces/{team}/billing/changes";
        s.Stripe.AdjustPreview = q => q with { AmountDueCents = q.AmountDueCents - 500 };
        var preview = await owner.Client.PostJsonAsync(url + "/preview", Seats(1, interval: "yearly"), HttpStatusCode.OK);
        preview.Str("proration").Should().Be("-15.00");
        preview.Str("amountDueNow").Should().Be("280.00", "$300 yearly minus $15 unused time and a $5 discount");
        var instant = s.Stripe.LastPreviewChange!.ProrationDate;
        instant.Should().NotBeNull();
        s.Factory.Time.Advance(TimeSpan.FromMinutes(2));
        await owner.Client.PostJsonAsync(url, Seats(1, preview.Str("previewRevision"), "yearly"), HttpStatusCode.OK);
        s.Stripe.LastPreviewChange!.ProrationDate.Should().Be(instant);
        s.Stripe.Updates.Single().Update.ProrationDate.Should().Be(instant);
    }

    [Fact]
    public async Task Missing_incomplete_or_future_invoices_do_not_authorize_an_immediate_charge()
    {
        await using var s = BillingSetup.Create();
        var owner = new TestUser(s.Factory, "First");
        var team = (await owner.CreateTeamAsync("Acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 1);
        var url = $"/api/workspaces/{team}/billing/changes";
        var preview = await owner.Client.PostJsonAsync(url + "/preview", Seats(2), HttpStatusCode.OK);
        s.Stripe.AdjustPreview = _ => null;
        await owner.Client.PostJsonAsync(url + "/preview", Seats(2), HttpStatusCode.BadGateway);
        await owner.Client.PostJsonAsync(url, Seats(2, preview.Str("previewRevision")), HttpStatusCode.BadGateway);
        s.Stripe.AdjustPreview = q => q with { NextPaymentAt = subscription.PeriodEnd };
        await owner.Client.PostJsonAsync(url + "/preview", Seats(2), HttpStatusCode.BadGateway);
        s.Stripe.AdjustPreview = q => q with { BillingReason = "subscription_cycle" };
        await owner.Client.PostJsonAsync(url + "/preview", Seats(2), HttpStatusCode.BadGateway);
        s.Stripe.AdjustPreview = q => q with
        {
            BillingReason = "subscription_update", NextPaymentAt = s.Factory.Time.GetUtcNow().UtcDateTime.AddSeconds(10)
        };
        await owner.Client.PostJsonAsync(url + "/preview", Seats(2), HttpStatusCode.OK);
        s.Stripe.AdjustPreview = q => q with { Incomplete = true };
        await owner.Client.PostJsonAsync(url + "/preview", Seats(2), HttpStatusCode.BadGateway);
        s.Stripe.Updates.Should().BeEmpty();
    }
}
