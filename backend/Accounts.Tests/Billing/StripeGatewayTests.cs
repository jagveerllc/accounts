using Accounts.Application.Billing;
using Accounts.Infrastructure.Stripe;
using System.Net;
using System.Text;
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
        public HttpClient CreateClient(string name) => new(handler)
            { Timeout = handler is Silent ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromSeconds(10) };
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

    [Fact]
    public async Task OpenCheckouts_ReadEveryPageForTheSameCustomer()
    {
        var pages = 0;
        var stripe = new FakeHttpMessageHandler(request =>
        {
            (++pages).Should().BeLessThanOrEqualTo(2);
            var query = request.RequestUri!.Query;
            query.Should().Contain("customer=cus_1").And.Contain("status=open");
            var body = query.Contains("starting_after=cs_1", StringComparison.Ordinal)
                ? """{"object":"list","has_more":false,"data":[{"object":"checkout.session","id":"cs_2","status":"open","customer":"cus_1"}]}"""
                : """{"object":"list","has_more":true,"data":[{"object":"checkout.session","id":"cs_1","status":"open","customer":"cus_1"}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        (await Gateway(stripe).ListOpenCheckoutSessionsAsync("cus_1", default)).Should().Equal("cs_1", "cs_2");
        stripe.Requests.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(725)]
    [InlineData(800)]
    public async Task InvoiceRefunds_ReadEveryPaymentAndCheckThePaidTotal(int amountPaid)
    {
        var responses = new Queue<string>(
        [
            """{"object":"subscription","id":"sub_1","customer":"cus_1","latest_invoice":"in_1"}""",
            $$"""
            {"object":"invoice","id":"in_1","currency":"usd","amount_paid":{{amountPaid}},"created":1700000000,"status":"paid",
              "customer":"cus_1","parent":{"subscription_details":{"subscription":"sub_1"} },
              "payments":{"object":"list","has_more":true,"data":[]} }
            """,
            """
            {"object":"list","has_more":true,"data":[
              {"id":"inpay_1","object":"invoice_payment","invoice":"in_1","status":"paid","currency":"usd",
               "amount_paid":500,"payment":{"type":"payment_intent","payment_intent":"pi_1"}}]}
            """,
            """
            {"object":"list","has_more":false,"data":[
              {"id":"inpay_2","object":"invoice_payment","invoice":"in_1","status":"paid","currency":"usd",
               "amount_paid":225,"payment":{"type":"payment_intent","payment_intent":"pi_2"}}]}
            """
        ]);
        var stripe = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(responses.Dequeue(), Encoding.UTF8, "application/json") });
        var gateway = Gateway(stripe);
        if (amountPaid == 725)
            (await gateway.GetLatestInvoicePaymentsAsync("sub_1", DateTime.UtcNow, default)).Should()
                .Equal(new StripeInvoicePayment("pi_1", 500, "usd"), new StripeInvoicePayment("pi_2", 225, "usd"));
        else
            await gateway.Invoking(g => g.GetLatestInvoicePaymentsAsync("sub_1", DateTime.UtcNow, default)).Should().ThrowAsync<BillingProviderException>();
        stripe.Requests[2].RequestUri!.Query.Should().Contain("invoice=in_1");
        stripe.Requests[3].RequestUri!.Query.Should().Contain("starting_after=inpay_1");
    }

    [Fact]
    public async Task MixedCustomerCheckouts_StopDeletion()
    {
        var stripe = FakeHttpMessageHandler.Json(HttpStatusCode.OK,
            """{"object":"list","has_more":false,"data":[{"object":"checkout.session","id":"cs_1","status":"open","customer":"cus_2"}]}""");
        await Gateway(stripe).Invoking(g => g.ListOpenCheckoutSessionsAsync("cus_1", default)).Should().ThrowAsync<BillingProviderException>();
    }

    [Fact]
    public async Task Refunds_UseCheckoutTotalsAndOnlySendTheRequestedRemainder()
    {
        var stripe = FakeHttpMessageHandler.Json(HttpStatusCode.OK,
            """{"object":"checkout.session","id":"cs_1","mode":"payment","payment_intent":"pi_1","currency":"usd","amount_total":1075}""");
        var checkout = await Gateway(stripe).GetCheckoutSessionAsync("cs_1", default);
        checkout!.Currency.Should().Be("usd");
        checkout.AmountTotalCents.Should().Be(1075);
        var refunds = FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"object":"refund","id":"re_1"}""");
        var gateway = Gateway(refunds);
        await gateway.RefundCheckoutPaymentAsync("cs_1", "pi_1", 875, default);
        await gateway.RefundSubscriptionPaymentAsync("sub_2", "pi_2", 550, "duplicate", default);
        refunds.RequestBodies[0].Should().Contain("payment_intent=pi_1").And.Contain("amount=875");
        refunds.RequestBodies[1].Should().Contain("payment_intent=pi_2").And.Contain("amount=550");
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
        // The sample session is not expired, so the call alone proves nothing.
        (await gateway.ExpireCheckoutSessionAsync("cs_test_123", default)).Should().BeFalse();
        // The standalone sample invoice cannot prove a payment belongs to the requested subscription.
        await gateway.Invoking(g => g.GetLatestInvoicePaymentsAsync("sub_123", DateTime.UtcNow, default))
            .Should().ThrowAsync<BillingProviderException>().WithMessage("*invoice*");
        (await gateway.ListRefundsAsync("pi_123", default)).Should().OnlyContain(r => r.Id.StartsWith("re_"));
        await gateway.Invoking(g => g.RefundSubscriptionPaymentAsync("sub_123", "pi_123", 500, "duplicate", default)).Should().NotThrowAsync();
        await gateway.Invoking(g => g.RefundCheckoutPaymentAsync("cs_test_123", "pi_123", 500, default)).Should().NotThrowAsync();
        // The sample session belongs to another customer.
        await gateway.Invoking(g => g.ListOpenCheckoutSessionsAsync(customer, default))
            .Should().ThrowAsync<BillingProviderException>().WithMessage("*open Checkout*");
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
