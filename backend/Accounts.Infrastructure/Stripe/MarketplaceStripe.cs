using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Application.Commerce;
using Accounts.Application.Common;
using Accounts.Domain.Common;
using Accounts.Domain.Commerce;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Stripe;

public sealed record OrderTerms(SaleOffer Offer, FeeSnapshot Fee, int RefundDays, string CreatorAccount,
    string Country, string Installation, bool Live, string ReturnBase, bool AutomaticTax,
    string? BankCurrency = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CreatorTerms? Creator = null);

/// <summary>Frozen when the buyer accepts the license. Legacy orders keep their original JSON shape.</summary>
public sealed record CreatorTerms(Guid Listing, string ArtifactType, string Version, string License,
    string TermsVersion, string WorkspaceId, CreatorPolicy Policy, bool Adult = false, string? BuyerCountry = null);
public sealed record FeeSnapshot(int BasisPoints, long Minimum);
public sealed record Seller(string Account, string Country, bool Ready, string[]? PayoutCurrencies = null)
{
    public bool Eligible(MarketplaceOptions policy, string country, string currency, int days) =>
        Ready && Country == country && policy.Permits(country, currency, days) &&
        policy.Routes.Any(r => r.CreatorCountry == country && r.Currency == currency &&
            PayoutCurrencies?.Contains(r.SettlementCurrency, StringComparer.Ordinal) == true);
}
public sealed record ChargeState(string Id, string Currency, long Amount, long Refund, long Disputed, bool Pending,
    DateTimeOffset PaidAt, long Tax, DateTimeOffset? End, string? Invoice, string? BalanceId = null,
    string? BalanceCurrency = null, long BalanceAmount = 0, long ProcessingFee = 0, decimal? ExchangeRate = null,
    IReadOnlyList<BalanceAdjustment>? Adjustments = null, DateTimeOffset ObservedAt = default, string? RemedyEvidence = null)
{
    /// <summary>Where the tax was due, such as <c>US-WA</c>. Null without tax: nobody needs to know where the buyer lives then.</summary>
    public string? TaxRegion { get; init; }

    /// <summary>The country of the billing address given to Stripe, to compare with what the buyer said. It isn't stored.</summary>
    public string? BuyerCountry { get; init; }

    /// <summary>Until when Stripe takes our answer to a dispute. Null without one, and once it is answered.</summary>
    public DateTimeOffset? DisputeDue { get; init; }
}

/// <summary>
/// The marketplace's Stripe client: creators' connected accounts (Connect v2), their checkouts, transfers and refunds,
/// with the installation's key. Plans and usage go through
/// <see cref="StripeBillingGateway"/>. A call Stripe refuses or doesn't answer is a
/// <see cref="BillingProviderException"/>; an answer that doesn't match our records is an <see cref="InvalidDataException"/>.
/// </summary>
public sealed partial class MarketplaceStripe(IHttpClientFactory clients, IOptions<StripeOptions> credentials,
    IOptions<MarketplaceOptions> settings, IOptions<AppOptions> app)
{
    public const string Client = "marketplace-stripe";
    private readonly MarketplaceOptions _settings = settings.Value;
    private static string PathId(string id) => id.Length is > 0 and < 256 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? id : throw new InvalidDataException("Unexpected provider ID.");

    public static string? Text(JsonElement element, params string[] keys)
    {
        foreach (var key in keys)
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(key, out element)) return null;
        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }

    private async Task<JsonElement> Request(string route, CancellationToken ct, string? key = null,
        object? body = null, string? account = null)
    {
        var options = credentials.Value;
        using var http = clients.CreateClient(Client);
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post,
            "https://api.stripe.com/" + route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        request.Headers.Add("Stripe-Version", StripeApi.MarketplaceVersion);
        if (account is not null) request.Headers.Add("Stripe-Account", PathId(account));
        if (key is not null) request.Headers.Add("Idempotency-Key", _settings.InstallationId + ":" + key);
        if (body is Dictionary<string, string> fields) request.Content = new FormUrlEncodedContent(fields);
        else if (body is not null) request.Content = JsonContent.Create(body);
        JsonElement result;
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) throw await Failed(response, ct);
            result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException ||
                                   ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new BillingProviderException("Stripe can't be reached.", inner: ex);
        }
        if (result.TryGetProperty("livemode", out var live) && live.GetBoolean() != _settings.Live)
            throw new InvalidDataException("Stripe returned a different mode.");
        return result;
    }

    /// <summary>
    /// Stripe's refusal. Only an answer that rules out that anything happened is <see cref="BillingProviderException.Refused"/>:
    /// a conflict, a rate limit, a server error or a reused key says nothing about an earlier attempt.
    /// </summary>
    private static async Task<BillingProviderException> Failed(HttpResponseMessage response, CancellationToken ct)
    {
        string? type = null, code = null;
        try
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            type = Text(body, "error", "type");
            code = Text(body, "error", "code");
        }
        catch (JsonException)
        {
            // Not Stripe's error format (a proxy's page): the status says enough.
        }
        var refused = type != "idempotency_error" && response.StatusCode is HttpStatusCode.BadRequest or
            HttpStatusCode.PaymentRequired or HttpStatusCode.Forbidden or HttpStatusCode.NotFound;
        return new BillingProviderException(
            $"Stripe refused the marketplace request ({(int)response.StatusCode}{(code ?? type) switch { { } reason => ", " + reason, _ => "" }}).",
            code ?? type, refused: refused);
    }

    public async Task VerifyPlatform(CancellationToken ct)
    {
        var profile = await Request("v1/account", ct);
        if (Text(profile, "id") != _settings.PlatformAccount || Text(profile, "country") != _settings.OperatorCountry)
            throw new InvalidOperationException("Wrong marketplace Stripe account or operator country.");
    }

    public async Task<string> CreateSeller(string owner, string country, string verifiedEmail, CancellationToken ct)
    {
        await VerifyPlatform(ct);
        var created = await Request("v2/core/accounts", ct, "seller:" + owner, new
        {
            contact_email = verifiedEmail,
            identity = new { country = country.ToLowerInvariant() },
            dashboard = "express",
            defaults = new { responsibilities = new { fees_collector = "application", losses_collector = "application" } },
            configuration = new { recipient = new { capabilities = new
                { stripe_balance = new { stripe_transfers = new { requested = true } } } } },
            metadata = new { installation = _settings.InstallationId, seller = owner }
        });
        return PathId(created.GetProperty("id").GetString()!);
    }

    /// <summary>
    /// Asks Stripe for a creator's 1099: it then wants their name, address and tax number, and holds payouts above its limit
    /// without them. Nothing outside the US.
    /// </summary>
    public async Task RequestTaxForm(string seller, string country, CancellationToken ct)
    {
        if (country == "US")
            await Request($"v1/accounts/{PathId(seller)}/capabilities/tax_reporting_us_1099_misc", ct, "seller-tax:" + PathId(seller),
                new Dictionary<string, string> { ["requested"] = "true" });
    }

    public async Task<Seller> SellerState(string seller, CancellationToken ct)
    {
        var account = await Request($"v2/core/accounts/{PathId(seller)}?include=configuration.recipient&include=identity", ct);
        var country = Text(account, "identity", "country")?.ToUpperInvariant() ?? "";
        var ready = Text(account, "configuration", "recipient", "capabilities", "stripe_balance", "stripe_transfers", "status") == "active";
        if (!ready) return new(seller, country, false);
        // The v2 transfer capability alone does not establish bank payout eligibility.
        var details = await Request("v1/accounts/" + PathId(seller), ct);
        if (Text(details, "id") != seller || Text(details, "country") != country ||
            !details.TryGetProperty("payouts_enabled", out var enabled) || enabled.ValueKind != JsonValueKind.True ||
            (country != _settings.OperatorCountry && Text(details,"tos_acceptance","service_agreement") != "full"))
            return new(seller, country, false);
        var banks = await Request("v1/accounts/" + PathId(seller) + "/external_accounts?object=bank_account&limit=100", ct);
        var currencies = banks.GetProperty("data").EnumerateArray().Where(b =>
            Text(b,"country") == country && Text(b,"status") is ("new" or "validated" or "verified") &&
            b.TryGetProperty("default_for_currency",out var primary) && primary.ValueKind == JsonValueKind.True)
            .Select(b => Text(b,"currency")).OfType<string>().Distinct().ToArray();
        return new(seller, country, currencies.Length != 0, currencies);
    }

    public async Task<string> EmbeddedSession(string seller, CancellationToken ct)
    {
        await VerifyPlatform(ct);
        var fields = new Dictionary<string, string> { ["account"] = PathId(seller) };
        foreach (var component in new[] { "account_onboarding", "notification_banner", "account_management", "payouts", "documents" })
            fields[$"components[{component}][enabled]"] = "true";
        var session = await Request("v1/account_sessions", ct, Guid.NewGuid().ToString("N"), fields);
        return session.GetProperty("client_secret").GetString()!;
    }

    public async Task<string> Dashboard(string seller, CancellationToken ct)
    {
        await VerifyPlatform(ct);
        var link = await Request("v2/core/account_links", ct, Guid.NewGuid().ToString("N"), new
        {
            account = PathId(seller),
            use_case = new { type = "account_dashboard", account_dashboard = new
                { refresh_url = app.Value.BuildUrl("marketplace") } }
        });
        return link.GetProperty("url").GetString()!;
    }

    /// <summary>
    /// How Stripe Tax knows a creator's title: sold once, without an end date. A tip buys nothing, so it isn't taxed.
    /// </summary>
    private static string TaxCode(SaleOffer offer, CreatorTerms creator) => offer.Kind == "tip" ? "txcd_90020001" : creator.ArtifactType switch
    {
        "game" => "txcd_10201000",
        "story" or "poem" => "txcd_10302000",
        "track" => "txcd_10401100",
        "image" => "txcd_10501000",
        _ => "txcd_10000000"
    };

    /// <param name="email">A creator's buyer: their verified address, for Checkout and Stripe's receipt.</param>
    public async Task<JsonElement> Checkout(Guid id, OrderTerms terms, string? email, CancellationToken ct)
    {
        var offer = terms.Offer;
        var reference = id.ToString("N");
        var fields = new Dictionary<string, string>
        {
            ["mode"] = offer.Recurring ? "subscription" : "payment",
            ["success_url"] = terms.ReturnBase + "?order=" + reference,
            // Back to the page with this offer, not to a list of purchases.
            ["cancel_url"] = terms.ReturnBase + $"?product={Uri.EscapeDataString(offer.Product)}&resource={Uri.EscapeDataString(offer.Resource)}" +
                (terms.Creator is { } title ? "&artifact=" + Uri.EscapeDataString(title.ArtifactType) : ""),
            ["line_items[0][price_data][currency]"] = offer.Currency,
            ["line_items[0][price_data][unit_amount]"] = offer.Amount.ToString(CultureInfo.InvariantCulture),
            ["line_items[0][price_data][product_data][name]"] = offer.Label,
            ["line_items[0][price_data][tax_behavior]"] = "exclusive",
            ["line_items[0][quantity]"] = "1",
            ["automatic_tax[enabled]"] = terms.AutomaticTax ? "true" : "false",
            ["adaptive_pricing[enabled]"] = "false",
            ["metadata[marketplace_order]"] = reference,
            ["metadata[installation]"] = terms.Installation,
            ["integration_identifier"] = "accounts_market_" + string.Concat(reference.Take(8).Select(c => (char)('a' + Convert.ToInt32(c.ToString(), 16))))
        };
        if (terms.Creator is { } creator)
        {
            fields["line_items[0][price_data][product_data][description]"] = creator.License;
            fields["line_items[0][price_data][product_data][tax_code]"] = TaxCode(offer, creator);
            // The creator pays the processing fee, so nobody can choose a method that costs a multiple of a card.
            fields["allowed_payment_method_types[0]"] = "card";
            // Creators' titles are sold in one country. With automatic tax Stripe asks for the country and the postal code anyway.
            if (!terms.AutomaticTax) fields["billing_address_collection"] = "required";
            // At most 10 of the 22 characters on a bank statement: the account's own prefix can have the other 10.
            var statement = string.Concat(offer.Product.Where(char.IsAsciiLetterOrDigit).Take(10)).ToUpperInvariant();
            if (statement.Any(char.IsAsciiLetter)) fields["payment_intent_data[statement_descriptor_suffix]"] = statement;
            if (email != null) fields["customer_email"] = fields["payment_intent_data[receipt_email]"] = email;
        }
        var target = offer.Recurring ? "subscription_data" : "payment_intent_data";
        fields[target + "[metadata][marketplace_order]"] = reference;
        fields[target + "[metadata][installation]"] = terms.Installation;
        if (offer.Recurring)
            fields["line_items[0][price_data][recurring][interval]"] = offer.Kind == "monthly" ? "month" : "year";
        return await Request("v1/checkout/sessions", ct, "checkout:" + reference, fields);
    }

    public Task<JsonElement> ExpireSession(string id, CancellationToken ct) =>
        Request("v1/checkout/sessions/" + PathId(id) + "/expire", ct, "expire:" + id, new Dictionary<string,string>());

    public Task<JsonElement> Session(string id, CancellationToken ct) =>
        Request("v1/checkout/sessions/" + PathId(id) + "?expand[]=total_details.breakdown", ct);

    /// <summary>Where a completed session's tax was due (<see cref="ChargeState.TaxRegion"/>).</summary>
    public static string? TaxRegion(JsonElement session)
    {
        if (!session.TryGetProperty("total_details", out var totals) || totals.ValueKind != JsonValueKind.Object ||
            !totals.TryGetProperty("breakdown", out var breakdown) || breakdown.ValueKind != JsonValueKind.Object ||
            !breakdown.TryGetProperty("taxes", out var taxes)) return null;
        foreach (var tax in taxes.EnumerateArray())
            if (tax.GetProperty("amount").GetInt64() > 0 && Text(tax, "rate", "country") is { Length: 2 } country)
                return Text(tax, "rate", "state") is { Length: > 0 and <= 8 } state ? country + "-" + state : country;
        return null;
    }
    public Task<JsonElement> Invoice(string id, CancellationToken ct) =>
        Request("v1/invoices/" + PathId(id) + "?expand[]=payments.data.payment.payment_intent", ct);
    public Task<JsonElement> Intent(string id, CancellationToken ct) =>
        Request("v1/payment_intents/" + PathId(id), ct);
    public Task<JsonElement> Subscription(string id, CancellationToken ct) =>
        Request("v1/subscriptions/" + PathId(id), ct);
    public Task<JsonElement> Cancel(string id, CancellationToken ct) =>
        Request("v1/subscriptions/" + PathId(id), ct, "end:" + id,
            new Dictionary<string,string> { ["cancel_at_period_end"] = "true" });

    /// <summary>A link to Stripe's receipt: what was bought, the tax, how it was paid and what came back.</summary>
    public async Task<string> Receipt(string charge, CancellationToken ct) =>
        Text(await Request("v1/charges/" + PathId(charge), ct), "receipt_url")
            ?? throw new InvalidDataException("Charge without a receipt.");

    public async Task<ChargeState> Charge(string charge, long tax, DateTimeOffset? end, string? invoice, CancellationToken ct)
    {
        var observedAt = DateTimeOffset.UtcNow;
        var current = await Request("v1/charges/" + PathId(charge) + "?expand[]=balance_transaction", ct);
        if (!current.GetProperty("paid").GetBoolean() || !current.GetProperty("captured").GetBoolean() ||
            Text(current, "status") != "succeeded") throw new InvalidDataException("Charge unconfirmed.");
        long disputed = 0, refunded = 0;
        var pending = false;
        DateTimeOffset? answer = null;
        if (Text(current,"id") != charge) throw new InvalidDataException("Charge identity mismatch.");
        var balance = current.GetProperty("balance_transaction");
        if (balance.ValueKind != JsonValueKind.Object || Text(balance,"id") == null ||
            Text(balance,"currency") == null || balance.GetProperty("amount").GetInt64() <= 0)
            throw new InvalidDataException("Pending charge settlement.");
        var currency = Text(current, "currency") ?? throw new InvalidDataException("Missing charge currency.");
        var gross = current.GetProperty("amount_captured").GetInt64();
        if (gross <= 0) throw new InvalidDataException("Invalid captured amount.");
        var settled = balance.GetProperty("amount").GetInt64();
        // Bind a reviewed dispute to the actual provider objects, including a replacement for the same amount.
        var evidence = new SortedDictionary<string, long>(StringComparer.Ordinal);
        var adjustments = await Adjustments(charge, ct, item =>
        {
            var status = Text(item, "status");
            if (string.IsNullOrWhiteSpace(status))
                throw new InvalidDataException("Missing dispute status.");
            if (status is "won" or "warning_closed" or "prevented") return;
            var amount = item.GetProperty("amount").GetInt64();
            if (amount <= 0) throw new InvalidDataException("Invalid dispute amount.");
            pending |= status != "lost";
            if (status is "needs_response" or "warning_needs_response")
            {
                var due = item.TryGetProperty("evidence_details", out var details) && details.ValueKind == JsonValueKind.Object &&
                    details.TryGetProperty("due_by", out var by) && by.ValueKind == JsonValueKind.Number
                    ? DateTimeOffset.FromUnixTimeSeconds(by.GetInt64()) : observedAt.AddDays(7);
                if (answer == null || due < answer) answer = due;
            }
            // The dispute may be denominated in the balance currency. Convert against this
            // charge's original settlement, never a current FX quote or an unrelated currency.
            var denomination = Text(item, "currency");
            if (denomination != currency)
            {
                if (denomination != Text(balance, "currency"))
                    throw new InvalidDataException("Dispute currency mismatch.");
                amount = BalanceConversion.Prorate(Math.Min(amount, settled), settled, gross);
            }
            evidence.Add("dispute:" + Text(item, "id"), amount);
            disputed += Math.Min(gross - disputed, amount);
        }, refund =>
        {
            if (Text(refund, "currency") != Text(current,"currency"))
                throw new InvalidDataException("Refund currency mismatch.");
            switch (Text(refund, "status"))
            {
                case "failed":
                case "canceled": return;
                case "succeeded":
                    var amount = refund.GetProperty("amount").GetInt64();
                    if (amount <= 0) throw new InvalidDataException("Invalid refund amount.");
                    evidence.Add("refund:" + Text(refund, "id"), amount);
                    refunded = checked(refunded + amount);
                    return;
                default:
                    // Wait for a definitive status before releasing earnings.
                    pending = true;
                    return;
            }
        });
        if (refunded != current.GetProperty("amount_refunded").GetInt64())
            throw new InvalidDataException("Charge and refund snapshots differ. Retry reconciliation.");
        return new(charge, currency, gross,
            current.GetProperty("amount_refunded").GetInt64(), disputed, pending,
            DateTimeOffset.FromUnixTimeSeconds(current.GetProperty("created").GetInt64()), tax, end, invoice,
            Text(balance,"id"), Text(balance,"currency"), balance.GetProperty("amount").GetInt64(),
            balance.GetProperty("fee").GetInt64(), balance.TryGetProperty("exchange_rate", out var rate) &&
                rate.ValueKind == JsonValueKind.Number ? rate.GetDecimal() : null,
            adjustments, observedAt, disputed == 0 ? null : CatalogProposal.Digest(evidence))
            { DisputeDue = answer };
    }

    /// <summary>
    /// Sends a creator's share, or takes back part of an earlier transfer (<paramref name="reverse"/>). A share comes from
    /// its own charge, except with <paramref name="fromBalance"/>: Stripe allows a charge to fund transfers only up to
    /// its amount in all, also after a reversal, so sending a share again takes it from the operator's balance.
    /// </summary>
    public async Task<string> Move(Guid id, string charge, string seller, string currency, long amount, string? reverse,
        bool fromBalance, CancellationToken ct)
    {
        var fields = new Dictionary<string, string>
        {
            ["amount"] = Math.Abs(amount).ToString(CultureInfo.InvariantCulture),
            ["metadata[operation]"] = id.ToString("N"),
            ["metadata[installation]"] = _settings.InstallationId
        };
        var path = "v1/transfers";
        if (reverse is null)
        {
            fields["destination"] = PathId(seller);
            fields["currency"] = currency;
            if (!fromBalance) fields["source_transaction"] = PathId(charge);
        }
        else path += "/" + PathId(reverse) + "/reversals";
        var result = await Request(path, ct, "move:" + id.ToString("N"), fields);
        return PathId(result.GetProperty("id").GetString()!);
    }

    /// <summary>
    /// How much of the operator's own balance stays in Stripe when it pays out to their bank, by currency in its smallest
    /// unit. <paramref name="freed"/> are currencies that need nothing any more.
    /// </summary>
    public Task KeepBalance(IReadOnlyDictionary<string, long> amounts, IEnumerable<string> freed, CancellationToken ct)
    {
        const string field = "payments[payouts][minimum_balance_by_currency]";
        var fields = amounts.ToDictionary(a => $"{field}[{a.Key}]", a => a.Value.ToString(CultureInfo.InvariantCulture));
        foreach (var currency in freed) fields[$"{field}[{currency}]"] = "";
        // Never the key of an earlier change to the same amount: Stripe would answer that one again and change nothing.
        return Request("v1/balance_settings", ct, "reserve:" + Guid.NewGuid().ToString("N"), fields);
    }

    /// <summary>Refunds what is left of a charge. The same charge and key refund it once.</summary>
    public Task Refund(string charge, long amount, string key, CancellationToken ct) =>
        Request("v1/refunds", ct, "refund:" + PathId(charge) + ":" + key, new Dictionary<string, string>
        {
            ["charge"] = PathId(charge),
            ["amount"] = amount.ToString(CultureInfo.InvariantCulture),
            ["metadata[installation]"] = _settings.InstallationId
        });

    /// <summary>
    /// The transfer or reversal made for one of our operations, or null when Stripe has none. Reads every page since
    /// <paramref name="since"/>; Stripe's lists are complete at once (its search isn't).
    /// </summary>
    public async Task<string?> FindMovement(Guid operation, string? transfer, string seller, DateTimeOffset since, CancellationToken ct)
    {
        await VerifyPlatform(ct);
        var list = transfer == null
            ? $"v1/transfers?destination={PathId(seller)}&created[gte]={since.ToUnixTimeSeconds()}&limit=100"
            : "v1/transfers/" + PathId(transfer) + "/reversals?limit=100";
        string? cursor = null;
        while (true)
        {
            var page = await Request(list + After(cursor), ct);
            string? last = null;
            foreach (var item in page.GetProperty("data").EnumerateArray())
            {
                last = Text(item, "id");
                if (Text(item, "metadata", "operation") == operation.ToString("N") &&
                    Text(item, "metadata", "installation") == _settings.InstallationId) return last;
            }
            if (!page.GetProperty("has_more").GetBoolean()) return null;
            if (last == null || last == cursor) throw new InvalidDataException("Transfer pagination stalled.");
            cursor = last;
        }
    }

    public async Task VerifyMovement(Guid operation, string reference, string? transfer, string seller, string charge,
        bool fromBalance, long amount, string currency, CancellationToken ct)
    {
        await VerifyPlatform(ct);
        var route = transfer == null ? "v1/transfers/" + PathId(reference)
            : "v1/transfers/" + PathId(transfer) + "/reversals/" + PathId(reference);
        var movement = await Request(route,ct);
        if (Text(movement,"id") != reference || Text(movement,"metadata","operation") != operation.ToString("N") ||
            Text(movement,"metadata","installation") != _settings.InstallationId ||
            Text(movement,"currency") != currency || movement.GetProperty("amount").GetInt64() != Math.Abs(amount) ||
            (transfer != null && Text(movement,"transfer") != transfer) ||
            (transfer == null && (Text(movement,"source_transaction") != (fromBalance ? null : charge) ||
                Text(movement,"destination") != seller)))
            throw new InvalidDataException("Provider operation does not match the saved transfer.");
    }

    private static string After(string? cursor) =>
        string.IsNullOrEmpty(cursor) ? "" : "&starting_after=" + PathId(cursor);

    public Task<JsonElement> PaidInvoices(string subscription, string? cursor,CancellationToken ct) =>
        Request("v1/invoices?status=paid&limit=100&subscription=" + PathId(subscription) + After(cursor),ct);

    public async Task<JsonElement> Payouts(string seller, CancellationToken ct, string? cursor = null)
    {
        await VerifyPlatform(ct);
        return await Request("v1/payouts?limit=100" + After(cursor), ct, account: seller);
    }
}
