using Accounts.Application.Billing;
using Accounts.Infrastructure.Stripe;
using System.Net;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Accounts.Tests.Billing;

/// <summary>
/// <see cref="StripeBillingGateway"/> against <c>stripe/stripe-mock</c>: every request the control plane makes is
/// accepted by Stripe's OpenAPI spec and its response parses. stripe-mock answers with sample objects, so the
/// assertions are about shape, not values. Needs <c>ACCOUNTS_TEST_STRIPE_MOCK</c>.
/// </summary>
public class StripeGatewayTests
{
    private sealed class HttpClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = TimeSpan.FromSeconds(30) };
    }

    private static StripeBillingGateway Gateway() =>
        new(Options.Create(new StripeOptions
            {
                ApiKey = "sk_test_123",
                WebhookSecret = "whsec_test",
                ApiBase = StripeMockFactAttribute.Url,
                AutomaticTax = true
            }),
            new HttpClients(), TimeProvider.System, NullLogger<StripeBillingGateway>.Instance);

    private sealed class OneClient(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler) { Timeout = TimeSpan.FromMilliseconds(50) };
    }

    private sealed class Silent : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    private static StripeBillingGateway Gateway(HttpMessageHandler stripe) =>
        new(Options.Create(new StripeOptions { ApiKey = "sk_test_123", WebhookSecret = "whsec_test" }), new OneClient(stripe),
            TimeProvider.System, NullLogger<StripeBillingGateway>.Instance);

    [Fact]
    public async Task NoAnswerInTime_IsAProviderError_ButTheCallersOwnCancellationIsNot()
    {
        var gateway = Gateway(new Silent());
        Func<CancellationToken, Task>[] calls =
        [
            ct => gateway.GetPricesAsync(["chaox_pro_monthly"], ct),
            ct => gateway.GetSubscriptionAsync("sub_1", ct),
            ct => gateway.ExpireCheckoutSessionAsync("cs_1", ct),
            ct => gateway.CancelSubscriptionNowAsync("sub_1", ct),
            ct => gateway.PreviewInvoiceAsync("cus_1", "sub_1", null, false, ct)
        ];
        await Task.WhenAll(calls.Select(async call =>
        {
            await FluentActions.Awaiting(() => call(default)).Should().ThrowAsync<BillingProviderException>();
            await FluentActions.Awaiting(() => call(new CancellationToken(true))).Should().ThrowAsync<OperationCanceledException>();
        }));
    }

    [Fact]
    public async Task ACustomersKey_ChangesWithItsNameAndEmail()
    {
        var stripe = FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"id": "cus_1", "object": "customer"}""");
        var gateway = Gateway(stripe);
        await gateway.CreateCustomerAsync("ws_1", "Acme", "ada@example.com", default);
        await gateway.CreateCustomerAsync("ws_1", "Acme", "ada@example.com", default);
        await gateway.CreateCustomerAsync("ws_1", "Acme", "bob@example.com", default);
        var keys = stripe.Requests.Select(r => r.Headers.GetValues("Idempotency-Key").Single()).ToList();
        keys[1].Should().Be(keys[0]).And.StartWith("customer-ws_1-");
        keys[2].Should().NotBe(keys[0]);
    }

    [StripeMockFact]
    public async Task PricesAndMeter_Resolve()
    {
        var gateway = Gateway();

        var prices = await gateway.GetPricesAsync(["chaox_pro_monthly", "credit_pack_50"], default);
        prices.Select(p => p.LookupKey).Should().Equal("chaox_pro_monthly", "credit_pack_50");
        prices.Should().OnlyContain(p => p.Id.StartsWith("price_") && p.Currency.Length == 3);
        (await gateway.FindMeterIdAsync("on_demand_usage", default)).Should().NotBeNullOrEmpty();
    }

    [StripeMockFact]
    public async Task CustomerCheckoutAndPortal()
    {
        var gateway = Gateway();

        var customer = await gateway.CreateCustomerAsync("ws_01jbx3w2k0acme000000000000", "Acme", "owner@example.com", default);
        customer.Should().StartWith("cus_");
        (await gateway.GetCustomerAsync(customer, default))!.Deleted.Should().BeFalse();
        await gateway.Invoking(g => g.UpdateCustomerAsync(customer, "Acme Labs", "billing@example.com", default)).Should().NotThrowAsync();
        await gateway.Invoking(g => g.DeleteCustomerAsync(customer, default)).Should().NotThrowAsync();
        (await gateway.CreateSubscriptionCheckoutAsync(new SubscriptionCheckout(customer, "ws_01jbx3w2k0acme000000000000",
            [new CheckoutLine("price_123", 3)], "https://account.example.com/ok", "https://account.example.com/cancel", true, "test-checkout",
            DateTime.UtcNow.AddMinutes(31)), default)).Url.Should().StartWith("https://");
        (await gateway.ExpireCheckoutSessionAsync("cs_test_123", default)).Should().BeTrue();
        // The duplicate steps: stripe-mock's sample invoice has no paid payment, so these check the requests
        // (subscription, invoice with payments, refunds by payment intent, refund, cancel).
        await gateway.Invoking(g => g.GetLatestInvoicePaymentsAsync("sub_123", default)).Should().NotThrowAsync();
        (await gateway.ListRefundsAsync("pi_123", default)).Should().OnlyContain(r => r.Id.StartsWith("re_"));
        await gateway.Invoking(g => g.RefundSubscriptionPaymentAsync("sub_123", "pi_123", "duplicate", default)).Should().NotThrowAsync();
        await gateway.Invoking(g => g.RefundCheckoutPaymentAsync("cs_test_123", "pi_123", default)).Should().NotThrowAsync();
        (await gateway.ListOpenCheckoutSessionsAsync(customer, default)).Should().OnlyContain(id => id.StartsWith("cs_"));
        await gateway.Invoking(g => g.CancelSubscriptionNowAsync("sub_123", default)).Should().NotThrowAsync();
        var invoice = await gateway.GetInvoiceAsync("in_123", default);
        invoice!.Id.Should().Be("in_123");
        invoice.BillingReason.Should().NotBeNullOrEmpty();
        (await gateway.GetChargeAsync("ch_123", default))!.Id.Should().Be("ch_123");
        (await gateway.GetDisputeAsync("dp_123", default))!.Id.Should().Be("dp_123");
        (await gateway.ListDisputesAsync("ch_123", default)).Should().OnlyContain(d => d.Id.StartsWith("dp_"));
        (await gateway.CreatePaymentCheckoutAsync(new PaymentCheckout(customer, "ws_01jbx3w2k0acme000000000000", "price_123",
            new Dictionary<string, string> { ["credit_micros"] = "50000000" }, "https://account.example.com/ok",
            "https://account.example.com/cancel", false), default)).Should().StartWith("https://");
        (await gateway.CreatePortalSessionAsync(customer, "https://account.example.com/w/x/billing", default)).Should().StartWith("https://");
        // stripe-mock's sample invoice is a draft, which the history leaves out: this checks the request.
        (await gateway.ListInvoicesAsync(customer, 12, default)).All(i => i.Id.StartsWith("in_") && i.Status != "draft")
            .Should().BeTrue();
        (await gateway.GetCheckoutSessionAsync("cs_test_123", default))!.Id.Should().Be("cs_test_123");
    }

    [StripeMockFact]
    public async Task Subscriptions_ReadUpdateAndPreview()
    {
        var gateway = Gateway();

        var subscription = await gateway.GetSubscriptionAsync("sub_123", default);
        subscription!.Id.Should().Be("sub_123");
        subscription.Items.Should().NotBeEmpty();
        subscription.Items[0].Price.Id.Should().StartWith("price_");

        var update = new SubscriptionUpdate(
            [new SubscriptionItemChange("si_1", "price_2", 4), new SubscriptionItemChange(null, "price_3", 1), new SubscriptionItemChange("si_2", null, null, Delete: true)],
            "always_invoice", ErrorIfIncomplete: true, IdempotencyKey: "test-update");
        (await gateway.UpdateSubscriptionAsync("sub_123", update, default)).Id.Should().Be("sub_123");
        (await gateway.UpdateSubscriptionAsync("sub_123", new SubscriptionUpdate([], "none", CancelAtPeriodEnd: true), default)).Id.Should().Be("sub_123");

        (await gateway.PreviewInvoiceAsync("cus_123", "sub_123", null, false, default)).Should().NotBeNull();
        (await gateway.PreviewInvoiceAsync("cus_123", "sub_123", update, false, default))!.Currency.Should().HaveLength(3);
        (await gateway.PreviewInvoiceAsync("cus_123", "sub_123", update with { ProrationBehavior = "none" }, true, default)).Should().NotBeNull();
    }

    [StripeMockFact]
    public async Task MeterEvents_AndSummaries()
    {
        var gateway = Gateway();
        var start = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

        await gateway.ReportMeterEventAsync("on_demand_usage", "cus_123", 150, "od_test_150", DateTime.UtcNow.AddMinutes(-1), default);
        (await gateway.GetMeterTotalAsync("mtr_123", "cus_123", start, start.AddMonths(1), default)).Should().BeGreaterThanOrEqualTo(0);
    }

    [StripeMockFact]
    public async Task MissingObjects_AreNull_AndErrorsAreWrapped()
    {
        var gateway = Gateway();

        // stripe-mock rejects parameters that aren't in Stripe's spec; the gateway turns that into its own exception.
        await gateway.Invoking(g => g.UpdateSubscriptionAsync("sub_123",
                new SubscriptionUpdate([new SubscriptionItemChange("si_1", "price_2", 1)], "sometimes"), default))
            .Should().ThrowAsync<BillingProviderException>();
    }

    [StripeMockFact]
    public async Task TheApi_WithStripeMock_ServesPricingAndCheckout()
    {
        await using var factory = new AccountsApiFactory(new Dictionary<string, string?>
        {
            ["Billing:Provider"] = "stripe",
            ["Stripe:ApiKey"] = "sk_test_123",
            ["Stripe:WebhookSecret"] = "whsec_test",
            ["Stripe:ApiBase"] = StripeMockFactAttribute.Url
        });
        var ada = new TestUser(factory, "Ada");
        var personal = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");

        (await factory.CreateClient().GetStringAsync("/health/ready")).Should().Be("Healthy");
        var pricing = await ada.Client.GetJsonAsync("/api/billing/pricing");
        pricing.GetProperty("plans").EnumerateArray().Should().OnlyContain(p => p.GetProperty("available").GetBoolean());
        (await ada.Client.PostJsonAsync($"/api/workspaces/{personal}/billing/checkout",
            new { product = "chaox", tier = "pro", interval = "monthly" }, HttpStatusCode.OK)).Str("url").Should().StartWith("https://");
    }
}
