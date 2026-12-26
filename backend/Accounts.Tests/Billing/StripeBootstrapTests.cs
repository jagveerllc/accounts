using System.Net;
using Accounts.Application.Billing;
using Accounts.Domain.Billing;
using Accounts.Infrastructure.Stripe;
using Accounts.StripeBootstrap;
using Accounts.Tests.Domain;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Stripe;

namespace Accounts.Tests.Billing;

public class StripeBootstrapTests
{
    private static readonly Bootstrapper.DesiredPrice Team = new("chaox_team_monthly", "jagveer_chaox", "usd", 3000, "month", false, "Team · Chaox · Monthly");

    private static Price Existing(long amount = 3000, string interval = "month", string product = "jagveer_chaox", string usage = "licensed") => new()
    {
        Id = "price_1", Active = true, UnitAmount = amount, Currency = "usd", ProductId = product, LookupKey = "chaox_team_monthly",
        Recurring = new PriceRecurring { Interval = interval, IntervalCount = 1, UsageType = usage }
    };

    [Fact]
    public void Matches_ComparesAmountIntervalProductAndUsageType()
    {
        Bootstrapper.Matches(Existing(), Team, null).Should().BeTrue();
        Bootstrapper.Matches(Existing(amount: 2900), Team, null).Should().BeFalse();
        Bootstrapper.Matches(Existing(interval: "year"), Team, null).Should().BeFalse();
        Bootstrapper.Matches(Existing(product: "prod_other"), Team, null).Should().BeFalse();
        Bootstrapper.Matches(Existing(usage: "metered"), Team, null).Should().BeFalse();
        Bootstrapper.ProductId("all-apps").Should().Be("jagveer_all_apps");
        Bootstrapper.ProductId("creator-duo", "indie").Should().Be("accounts.indie.creator-duo");
        Bootstrapper.IntervalOf(BillingInterval.Yearly).Should().Be("year");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADisabledWebhookEndpoint_IsReported_AndTurnedOnAgain(bool dryRun)
    {
        const string url = "https://account.example.com/api/stripe/webhook";
        var events = string.Join(",", HandleStripeEventCommandHandler.HandledTypes.Select(t => $"\"{t}\""));
        var api = new FakeHttpMessageHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.Method == HttpMethod.Post ? """{"id": "made_1"}"""
                : request.RequestUri!.AbsolutePath == "/v1/webhook_endpoints"
                    ? $$$"""
                        {"object": "list", "data": [{"id": "we_1", "object": "webhook_endpoint", "url": "{{{url}}}", "status": "disabled",
                         "api_version": "{{{StripeApi.Version}}}", "enabled_events": [{{{events}}}], "metadata": {"managed_by": "{{{Bootstrapper.ManagedBy}}}"}}]}
                        """
                    : """{"object": "list", "data": []}""")
        });
        var output = new StringWriter();

        await new Bootstrapper(new StripeClient("sk_test_123", httpClient: new SystemNetHttpClient(new HttpClient(api))), output)
            .RunAsync(new BootstrapOptions(PlanChangeTests.ExampleCatalog(), dryRun, ReplaceChanged: false, url, "https://account.example.com/"));

        output.ToString().Should().MatchRegex(@"update\s+webhook endpoint we_1 .*disabled");
        var updates = api.Requests.Zip(api.RequestBodies).Where(r => r.First.Method == HttpMethod.Post && r.First.RequestUri!.AbsolutePath == "/v1/webhook_endpoints/we_1").ToList();
        updates.Should().HaveCount(dryRun ? 0 : 1);
        updates.Count(r => r.Second.Contains("disabled=false", StringComparison.OrdinalIgnoreCase)).Should().Be(updates.Count);
    }

    [StripeMockFact]
    public async Task Bootstrap_RunsAgainstStripeMock()
    {
        var stripe = new StripeClient("sk_test_123", apiBase: StripeMockFactAttribute.Url, meterEventsBase: StripeMockFactAttribute.Url);
        var output = new StringWriter();
        var options = new BootstrapOptions(PlanChangeTests.ExampleCatalog(), DryRun: true, ReplaceChanged: false,
            WebhookUrl: "https://account.example.com/api/stripe/webhook", PortalReturnUrl: "https://account.example.com/");

        var dry = await new Bootstrapper(stripe, output).RunAsync(options);
        // stripe-mock's sample price has no lookup key, so every price is "missing".
        dry.Created.Should().BeGreaterThanOrEqualTo(16 + 3 + 2);

        // stripe-mock rejects API version 2026-10-28.endive when creating a webhook endpoint.
        // The dry run above still lists the endpoints.
        var result = await new Bootstrapper(stripe, output).RunAsync(options with { DryRun = false, WebhookUrl = null });
        result.MeterId.Should().NotBeNullOrEmpty();
        output.ToString().Should().Contain("price chaox_pro_monthly: 20.00 usd / month").And.Contain("price on_demand_usage: 0.01 usd / month per unit, metered");
    }
}
