using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Accounts.Application.Commerce;
using Accounts.Application.Catalog;
using Accounts.Application.Email;
using Accounts.Infrastructure.Stripe;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.TestSupport;

/// <summary>The real marketplace gateway with a closed set of canned Stripe resources, no network fallback.</summary>
internal sealed class MarketplaceStub : HttpMessageHandler
{
    internal sealed record Call(string Path, string? Key, string? Account, string Body)
    {
        public string Field(string key) => QueryHelpers.ParseQuery(Body).TryGetValue(key, out var value) ? value.ToString() : "";
    }

    public List<Call> Calls { get; } = [];
    public Func<Call,Task>? BeforeResponse { get; set; }
    public Guid Order { get; init; } = Guid.NewGuid();
    public bool Recurring { get; init; }
    public bool Tip { get; init; }
    public string OperatorCountry { get; init; } = "US";
    public string SellerCountry { get; init; } = "US";
    /// <summary>The connected account that Stripe answers with, one per creator.</summary>
    public string Seller { get; set; } = "acct_creator";
    public string BankCurrency { get; init; } = "usd";
    public string SettlementCurrency { get; init; } = "usd";
    public int Settled { get; init; } = 2000;
    public int ProcessingFee { get; init; }
    /// <summary>Sales tax on top of the price, due in Washington.</summary>
    public int Tax { get; init; }

    /// <summary>The country of the billing address the buyer gave to Stripe.</summary>
    public string BuyerCountry { get; init; } = "US";
    public bool CanDeliver { get; set; } = true;
    public List<(string Kind, string Resource, string Version, string Subject)> DeliveryRequests { get; } = [];
    public bool EnabledForPayouts { get; set; } = true;
    public bool FullAgreement { get; set; } = true;
    /// <summary>The next transfer happens, but its answer is lost.</summary>
    public bool DropTransferResponse { get; set; }
    public bool DropReversalResponse { get; set; }
    /// <summary>The next transfer never reaches Stripe.</summary>
    public bool LoseTransfer { get; set; }
    /// <summary>Stripe answers writes of money (transfers, refunds) with this error code.</summary>
    public string? RefuseMoney { get; set; }
    public bool Unreachable { get; set; }
    private readonly List<Call> _transfers = [];
    private string _key = "";
    public bool Live { get; set; }
    public bool Expired { get; set; }
    public bool PaidAtExpiry { get; set; }
    public string NewSessionId { get; set; } = "cs_story";
    public bool Open { get; set; }
    public bool CancelAtPeriodEnd { get; set; } = true;
    public bool Canceled { get; set; }
    public bool Unpaid { get; set; }
    public string DisputeCurrency { get; init; } = "usd";
    public long DisputeAmount { get; init; } = 2000;
    public string? DisputeStatus { get; set; }
    public DateTimeOffset DisputeDue { get; init; } = new(2031, 2, 3, 0, 0, 0, TimeSpan.Zero);
    public long Refunded { get; set; }
    public string RefundStatus { get; set; } = "succeeded";
    public bool DropRefundResponse { get; set; }
    public string RefundId { get; set; } = "re_story";
    public Func<Uri, object>? AdjustmentPage { get; init; }
    /// <summary>Changes the operator's settings, whose only offer is <c>story</c>.</summary>
    public Action<MarketplaceOptions>? Policy { get; init; }
    public object Metadata => new { marketplace_order = Order.ToString("N"), installation = "studio" };
    private long InvoiceEnd { get; } = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds();
    private long PaidAt { get; } = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds();

    public Dictionary<string, string?>? ProviderSettings { get; init; }
    public RecordingEmailSender? Mail { get; init; }

    public BillingSetup Start(TemporaryDatabase? db = null, Action<CatalogOptions>? catalog = null) => BillingSetup.Create(
        extension: catalog,
        settings: new(ProviderSettings ?? []) { ["Marketplace:Enabled"] = "true", ["Operator:Subjects:0"] = "sub-operator" },
        services: services =>
        {
            if (Mail != null) services.AddSingleton<IEmailSender>(Mail);
            services.PostConfigure<MarketplaceOptions>(o =>
            {
                o.AcceptOrders = o.ReleaseTransfers = true;
                o.InstallationId = "studio";
                o.OperatorCountry = OperatorCountry;
                o.PlatformAccount = "acct_platform";
                o.PublishableKey = "pk_test_studio";
                o.RefundDays = 1;
                o.Routes = [new PayoutRoute
                {
                    OperatorCountry = OperatorCountry, CreatorCountry = SellerCountry, Currency = "usd", SettlementCurrency = BankCurrency,
                    MaxDelayDays = 14, Approved = true, FullAgreement = true, Evidence = "test"
                }];
                o.SaleFees["usd"] = new(1000, 0);
                o.TipFees["usd"] = new(0, 0);
                o.Offers["story"] = new()
                {
                    Product = "ayrport", Resource = "story_one", Label = "Story", Currency = "usd", Amount = 2000,
                    CreatorSub = "sub-creator", Kind = Tip ? "tip" : Recurring ? "monthly" : "sale", Revision = 2, Enabled = true
                };
                o.DeliveryChecks.TryAdd("ayrport", new()
                {
                    Url = "https://delivery.example.test/check", Secret = new string('k', 32)
                });
                Policy?.Invoke(o);
                _key = o.Live ? "rk_live_accounts" : "rk_test_accounts";
            });
            services.AddHttpClient(Accounts.Infrastructure.Commerce.DeliveryCheck.Client).ConfigurePrimaryHttpMessageHandler(() => this);
            services.AddHttpClient(MarketplaceStripe.Client).ConfigurePrimaryHttpMessageHandler(() => this);
        },
        postgresConnectionString: db?.ConnectionString);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        if (uri.AbsoluteUri == "https://delivery.example.test/check" && request.Method == HttpMethod.Post &&
            request.Headers.GetValues("X-Delivery-Key").Single() == new string('k', 32))
        {
            var body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            if (body.Str("product") is not ("ayrport" or "chaox") || string.IsNullOrEmpty(body.Str("subject")) ||
                string.IsNullOrEmpty(body.Str("resource")) || string.IsNullOrEmpty(body.Str("version")))
                throw new InvalidOperationException("Missing delivery context.");
            DeliveryRequests.Add((body.Str("kind"), body.Str("resource"), body.Str("version"), body.Str("subject")));
            var answer = new HttpResponseMessage(CanDeliver ? HttpStatusCode.NoContent : HttpStatusCode.NotFound);
            answer.Headers.Add("X-Delivery-Check",body.Str("id"));
            return answer;
        }
        if (uri.Host != "api.stripe.com" || request.Headers.Authorization?.Parameter != _key)
            throw new InvalidOperationException("Unexpected marketplace provider or credential.");
        string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? values.Single() : null;
        var call = new Call(uri.AbsolutePath, Header("Idempotency-Key"), Header("Stripe-Account"),
            request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct));
        Calls.Add(call);
        if (BeforeResponse != null) await BeforeResponse(call);
        if (request.Method == HttpMethod.Post && call.Key?.StartsWith("studio:", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Write without an installation-scoped key.");
        if (Unreachable) throw new HttpRequestException("Simulated outage");
        var write = request.Method == HttpMethod.Post;
        if (write && call.Path is "/v1/transfers" or "/v1/refunds" or "/v1/transfers/tr_story/reversals" && RefuseMoney is { } refusal)
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
                { Content = JsonContent.Create(new { error = new { type = "invalid_request_error", code = refusal } }) };
        if (write && call.Path == "/v1/refunds")
        {
            Refunded += long.Parse(call.Field("amount"), CultureInfo.InvariantCulture);
            if (DropRefundResponse)
            {
                DropRefundResponse = false;
                throw new HttpRequestException("Simulated lost refund response");
            }
        }
        if (write && call.Path == "/v1/transfers")
        {
            if (LoseTransfer)
            {
                LoseTransfer = false;
                throw new HttpRequestException("Simulated lost transfer");
            }
            if (_transfers.All(t => t.Key != call.Key)) _transfers.Add(call);
            if (DropTransferResponse)
            {
                DropTransferResponse = false;
                throw new HttpRequestException("Simulated lost transfer response");
            }
        }
        if (write && call.Path == "/v1/transfers/tr_story/reversals" && DropReversalResponse)
        {
            DropReversalResponse = false;
            throw new HttpRequestException("Simulated lost reversal response");
        }
        if (call.Path == "/v1/subscriptions/sub_story" && call.Field("cancel_at_period_end") == "true")
            CancelAtPeriodEnd = true;
        if (call.Path == "/v1/checkout/sessions/cs_story/expire") Expired = true;
        object result = call.Path switch
        {
            "/v1/account" => new { id = "acct_platform", country = OperatorCountry },
            "/v2/core/accounts" => new { id = Seller, livemode = Live },
            var path when path == "/v2/core/accounts/" + Seller => new
            {
                id = Seller, identity = new { country = SellerCountry.ToLowerInvariant() },
                configuration = new { recipient = new { capabilities = new
                    { stripe_balance = new { stripe_transfers = new { status = "active" } } } } }
            },
            var path when path == $"/v1/accounts/{Seller}/capabilities/tax_reporting_us_1099_misc" => new { status = "active" },
            var path when path == "/v1/accounts/" + Seller => new
            {
                id = Seller, country = SellerCountry, payouts_enabled = EnabledForPayouts,
                tos_acceptance = new { service_agreement = FullAgreement ? "full" : "recipient" }
            },
            var path when path == $"/v1/accounts/{Seller}/external_accounts" => new
            {
                has_more = false, data = new[] { new
                    { @object = "bank_account", country = SellerCountry, currency = BankCurrency, default_for_currency = true, status = "verified" } }
            },
            "/v1/balance_settings" => new { @object = "balance_settings" },
            "/v1/account_sessions" => new { client_secret = "test_session" },
            "/v2/core/account_links" => new { url = "https://connect.stripe.com/express/test" },
            "/v1/payouts" => new
            {
                data = new[] { new { id = "po_demo", status = "paid", amount = 100, currency = "usd", arrival_date = PaidAt } },
                has_more = false
            },
            "/v1/checkout/sessions" => new { id = NewSessionId, url = "https://checkout.stripe.com/c/pay/" + NewSessionId },
            "/v1/checkout/sessions/cs_other" => new
            {
                id = "cs_other", mode = "payment", metadata = new { marketplace_order = Guid.Empty.ToString("N"), installation = "studio" }
            },
            "/v1/checkout/sessions/cs_story" or "/v1/checkout/sessions/cs_story/expire" => new
            {
                id = "cs_story", mode = Recurring ? "subscription" : "payment", metadata = Metadata,
                status = Expired ? "expired" : Open ? "open" : "complete",
                url = Open ? "https://checkout.stripe.com/c/pay/cs_story" : null,
                payment_status = Expired && PaidAtExpiry ? "paid" : Expired || Open || Unpaid ? "unpaid" : "paid", payment_intent = Recurring ? null : "pi_story",
                subscription = Recurring ? "sub_story" : null, invoice = Recurring ? "in_story" : null,
                customer_details = new { address = new { country = BuyerCountry } },
                total_details = new
                {
                    amount_tax = Tax,
                    breakdown = new { taxes = Tax == 0 ? Array.Empty<object>() : new object[]
                        { new { amount = Tax, rate = new { country = "US", state = "WA" } } } }
                }
            },
            "/v1/subscriptions/sub_story" => new { id = "sub_story", status = Canceled ? "canceled" : "active", metadata = Metadata, cancel_at_period_end = CancelAtPeriodEnd },
            "/v1/invoices" => new { data = new[] { new { id = "in_story" } }, has_more = false },
            "/v1/invoices/in_story" => new
            {
                id = "in_story", status = "paid", parent = new { subscription_details = new { subscription = "sub_story" } },
                payments = new { data = new[] { new { status = "paid", payment = new { payment_intent = "pi_story" } } } },
                lines = new { data = new[] { new { period = new { end = InvoiceEnd } } } }, total_taxes = Array.Empty<object>()
            },
            "/v1/payment_intents/pi_story" => new { id = "pi_story", latest_charge = "ch_story" },
            "/v1/charges/ch_story" => new
            {
                id = "ch_story", amount_captured = 2000 + Tax, currency = "usd", amount_refunded = RefundStatus == "succeeded" ? Refunded : 0,
                paid = true, captured = true, status = "succeeded", created = PaidAt, livemode = Live,
                receipt_url = "https://pay.stripe.com/receipts/payment/story",
                balance_transaction = new { id = "txn_story", currency = SettlementCurrency, amount = Settled + Tax,
                    fee = ProcessingFee, net = Settled + Tax - ProcessingFee, exchange_rate = Settled / 2000m }
            },
            "/v1/refunds" or "/v1/disputes" when AdjustmentPage != null => AdjustmentPage(uri),
            "/v1/refunds" => new
            {
                data = Refunded == 0 ? Array.Empty<object>() : new object[]
                {
                    new
                    {
                        id = RefundId, charge = "ch_story", currency = "usd", status = RefundStatus, amount = Refunded,
                        balance_transaction = new { id = "txn_refund", currency = "usd", amount = -Refunded, fee = 0 }
                    }
                },
                has_more = false
            },
            "/v1/disputes" => new
            {
                data = DisputeStatus == null ? Array.Empty<object>() : new object[]
                {
                    new
                    {
                        id = "dp_story", charge = "ch_story", status = DisputeStatus, amount = DisputeAmount, currency = DisputeCurrency,
                        evidence_details = new { due_by = DisputeDue.ToUnixTimeSeconds() },
                        balance_transactions = new[]
                        {
                            new { id = "txn_debit", currency = "usd", amount = -2000, fee = 0 },
                            new { id = "txn_return", currency = "usd", amount = 2000, fee = 0 }
                        }.Take(DisputeStatus == "won" ? 2 : 1).ToArray()
                    }
                },
                has_more = false
            },
            "/v1/balance_transactions/txn_return" => new { id = "txn_return", currency = "usd", amount = 2000, fee = 0 },
            "/v1/transfers" when write => Transfer(_transfers.FindIndex(t => t.Key == call.Key)),
            "/v1/transfers" => new { data = _transfers.Select((_, i) => Transfer(i)).Reverse(), has_more = false },
            "/v1/transfers/tr_story" => Transfer(0),
            "/v1/transfers/tr_story_2" => Transfer(1),
            "/v1/transfers/tr_story/reversals" => new { id = "trr_story" },
            _ => throw new InvalidOperationException("Unexpected Stripe path " + call.Path)
        };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
    }

    private object Transfer(int index)
    {
        var made = _transfers[index];
        return new
        {
            id = index == 0 ? "tr_story" : "tr_story_" + (index + 1),
            amount = long.Parse(made.Field("amount"), CultureInfo.InvariantCulture), currency = made.Field("currency"),
            source_transaction = made.Field("source_transaction") is { Length: > 0 } source ? source : null,
            destination = made.Field("destination"),
            metadata = new { installation = "studio", operation = made.Field("metadata[operation]") }
        };
    }
}
