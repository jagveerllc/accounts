using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Accounts.Application.Billing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stripe;
using Stripe.Checkout;

namespace Accounts.Infrastructure.Stripe;

/// <summary>
/// <see cref="IBillingGateway"/> with Stripe.net: everything about plans, payments and usage. The marketplace has a
/// small client of its own for creators' accounts (<see cref="MarketplaceStripe"/>). Stripe errors become
/// <see cref="BillingProviderException"/>; missing objects become null.
/// </summary>
public sealed class StripeBillingGateway : IBillingGateway
{
    public const string HttpClientName = "stripe";

    private readonly StripeClient _client;
    private readonly StripeOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<StripeBillingGateway> _logger;

    public StripeBillingGateway(
        IOptions<StripeOptions> options, IHttpClientFactory httpClients, TimeProvider time, ILogger<StripeBillingGateway> logger)
    {
        _options = options.Value;
        _time = time;
        _logger = logger;
        var http = new SystemNetHttpClient(
            httpClients.CreateClient(HttpClientName), maxNetworkRetries: 2,
            appInfo: new AppInfo { Name = "jagveer-accounts" }, enableTelemetry: false);
        var apiBase = _options.IsMock ? _options.ApiBase!.TrimEnd('/') : null;
        _client = new StripeClient(
            string.IsNullOrEmpty(_options.ApiKey) ? "sk_test_unset" : _options.ApiKey,
            httpClient: http,
            apiBase: apiBase,
            connectBase: apiBase,
            filesBase: apiBase,
            meterEventsBase: apiBase);
    }

    public async Task<IReadOnlyList<StripePrice>> GetPricesAsync(IReadOnlyCollection<string> lookupKeys, CancellationToken cancellationToken)
    {
        var prices = new List<StripePrice>();
        if (_options.IsMock)
        {
            // stripe-mock ignores filters and returns its sample price: give it each key's name.
            foreach (var key in lookupKeys)
            {
                var list = await Call(() => _client.V1.Prices.ListAsync(
                    new PriceListOptions { LookupKeys = [key], Limit = 1 }, null, cancellationToken));
                if (list.Data.FirstOrDefault() is { } sample)
                    prices.Add(Map(sample) with { LookupKey = key, Active = true });
            }
            return prices;
        }

        foreach (var chunk in lookupKeys.Chunk(10)) // Stripe takes at most 10 lookup keys per request
        {
            var list = await Call(() => _client.V1.Prices.ListAsync(
                new PriceListOptions { LookupKeys = chunk.ToList(), Active = true, Limit = 100 }, null, cancellationToken));
            prices.AddRange(list.Data.Select(Map));
        }
        return prices;
    }

    public async Task<string?> FindMeterIdAsync(string eventName, CancellationToken cancellationToken)
    {
        var meters = await Call(() => _client.V1.Billing.Meters.ListAsync(
            new global::Stripe.Billing.MeterListOptions { Status = "active", Limit = 100 }, null, cancellationToken));
        if (_options.IsMock)
            return meters.Data.FirstOrDefault()?.Id;
        return meters.Data.FirstOrDefault(m => m.EventName == eventName)?.Id;
    }

    public async Task<string> CreateCustomerAsync(string workspaceId, string name, string? email, CancellationToken cancellationToken)
    {
        var customer = await Call(() => _client.V1.Customers.CreateAsync(
            new CustomerCreateOptions
            {
                Name = name,
                Email = email,
                Metadata = new Dictionary<string, string> { ["workspace_id"] = workspaceId }
            },
            // With what the customer is called: for a day, Stripe refuses a key that comes back with other parameters.
            new RequestOptions
            {
                IdempotencyKey = $"customer-{workspaceId}-" +
                                 Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { name, email })))[..16]
            },
            cancellationToken));
        return customer.Id;
    }

    public async Task<StripeCustomer?> GetCustomerAsync(string customerId, CancellationToken cancellationToken)
    {
        var customer = await CallOrNull(() => _client.V1.Customers.GetAsync(customerId, null, null, cancellationToken));
        return customer is null ? null : new StripeCustomer(customer.Id, customer.Name, customer.Email, customer.Deleted == true);
    }

    public Task UpdateCustomerAsync(string customerId, string? name, string? email, CancellationToken cancellationToken) =>
        Call(() => _client.V1.Customers.UpdateAsync(customerId,
            new CustomerUpdateOptions { Name = name, Email = email }, null, cancellationToken));

    // Missing is fine: deleted already (an earlier attempt whose answer was lost), or never there.
    public Task DeleteCustomerAsync(string customerId, CancellationToken cancellationToken) =>
        CallOrNull(() => _client.V1.Customers.DeleteAsync(customerId, null, null, cancellationToken));

    public async Task<StartedCheckout> CreateSubscriptionCheckoutAsync(SubscriptionCheckout checkout, CancellationToken cancellationToken)
    {
        var metadata = new Dictionary<string, string> { ["workspace_id"] = checkout.WorkspaceId };
        var session = await Call(() => _client.V1.Checkout.Sessions.CreateAsync(
            new SessionCreateOptions
            {
                Mode = "subscription",
                Customer = checkout.CustomerId,
                ClientReferenceId = checkout.WorkspaceId,
                LineItems = checkout.Lines.Select(l => new SessionLineItemOptions { Price = l.PriceId, Quantity = l.Quantity }).ToList(),
                SubscriptionData = new SessionSubscriptionDataOptions { Metadata = metadata },
                Metadata = metadata,
                SuccessUrl = checkout.SuccessUrl,
                CancelUrl = checkout.CancelUrl,
                AutomaticTax = checkout.AutomaticTax ? new SessionAutomaticTaxOptions { Enabled = true } : null,
                CustomerUpdate = checkout.AutomaticTax ? new SessionCustomerUpdateOptions { Address = "auto", Name = "auto" } : null,
                ExpiresAt = checkout.ExpiresAt
            },
            new RequestOptions { IdempotencyKey = checkout.IdempotencyKey },
            cancellationToken));
        return new StartedCheckout(session.Id, session.Url, session.ExpiresAt == default ? checkout.ExpiresAt : session.ExpiresAt);
    }

    public async Task<bool> ExpireCheckoutSessionAsync(string id, CancellationToken cancellationToken)
    {
        // A missing session or failed expiry request is not proof that the buyer abandoned Checkout.
        var session = await CallUnless(() => _client.V1.Checkout.Sessions.ExpireAsync(id, null, null, cancellationToken), DoneOrGone)
            ?? await CallOrNull(() => _client.V1.Checkout.Sessions.GetAsync(id, null, null, cancellationToken));
        return session is { Status: "expired", PaymentStatus: "unpaid", SubscriptionId: null, PaymentIntentId: null }
            && session.Id == id;
    }

    public async Task<IReadOnlyList<string>> ListOpenCheckoutSessionsAsync(string customerId, CancellationToken cancellationToken)
    {
        // Finish paging before expiring any session, so the result set cannot shrink under our own cursor.
        return await Call(async () =>
        {
            var ids = new List<string>();
            await foreach (var session in _client.V1.Checkout.Sessions.ListAutoPagingAsync(
                               new SessionListOptions { Customer = customerId, Status = "open", Limit = 100 }, null, cancellationToken))
            {
                if (session.Status != "open") continue;
                if (session.CustomerId != customerId || string.IsNullOrEmpty(session.Id))
                    throw new BillingProviderException("Could not verify the open Checkout Sessions.");
                ids.Add(session.Id);
            }
            return ids;
        });
    }

    public async Task<IReadOnlyList<StripeInvoicePayment>> GetLatestInvoicePaymentsAsync(
        string subscriptionId, DateTime detectedAt, CancellationToken cancellationToken)
    {
        var subscription = await Call(() => _client.V1.Subscriptions.GetAsync(subscriptionId, null, null, cancellationToken));
        if (subscription.Id != subscriptionId || string.IsNullOrEmpty(subscription.CustomerId) ||
            subscription.LatestInvoiceId is not { Length: > 0 } invoiceId)
            throw new BillingProviderException("Could not verify the unwanted subscription's invoice.");
        var invoice = await Call(() => _client.V1.Invoices.GetAsync(invoiceId,
            new InvoiceGetOptions { Expand = ["payments"] }, null, cancellationToken));
        // A retry can span a renewal. Refunding the new invoice would leave the initial charge unresolved.
        if (invoice.Id != invoiceId || invoice.Parent?.SubscriptionDetails?.SubscriptionId != subscriptionId ||
            subscription.CustomerId != invoice.CustomerId || invoice.Created <= DateTime.UnixEpoch || invoice.Created > detectedAt ||
            invoice.Status is not ("paid" or "void") || invoice.Payments?.Data == null)
            throw new BillingProviderException("Reconcile the unwanted subscription's invoice history before refunding.");
        var payments = invoice.Payments.Data;
        if (invoice.Payments.HasMore)
            payments = await Call(async () =>
            {
                var all = new List<InvoicePayment>();
                await foreach (var payment in _client.V1.InvoicePayments.ListAutoPagingAsync(
                                   new InvoicePaymentListOptions { Invoice = invoiceId, Limit = 100 }, null, cancellationToken))
                    all.Add(payment);
                return all;
            });
        var paid = payments.Where(p => p.Status == "paid").ToList();
        if (payments.Any(p => p.Status is not ("paid" or "canceled")) ||
            paid.Any(p => p.InvoiceId != invoiceId || p.Payment?.PaymentIntentId is not { Length: > 0 } || p.AmountPaid is not > 0 ||
                p.Currency != invoice.Currency) || paid.Sum(p => (decimal)(p.AmountPaid ?? 0)) != invoice.AmountPaid ||
            paid.Select(p => p.Payment.PaymentIntentId).Distinct().Count() != paid.Count)
            throw new BillingProviderException("The invoice payments need reconciliation before a refund.");
        return paid.Select(p => new StripeInvoicePayment(p.Payment.PaymentIntentId, p.AmountPaid!.Value, invoice.Currency)).ToList();
    }

    public async Task<IReadOnlyList<StripeRefund>> ListRefundsAsync(string paymentIntentId, CancellationToken cancellationToken)
    {
        return await Call(async () =>
        {
            var refunds = new List<StripeRefund>();
            await foreach (var r in _client.V1.Refunds.ListAutoPagingAsync(
                               new RefundListOptions { PaymentIntent = paymentIntentId, Limit = 100 }, null, cancellationToken))
            {
                refunds.Add(new StripeRefund(r.Id, r.Amount, r.Status ?? "pending", r.Metadata?.GetValueOrDefault(DuplicateMetadata))
                {
                    ChargeId = r.PaymentIntentId == paymentIntentId ? r.ChargeId : null,
                    Currency = r.Currency
                });
            }
            return refunds;
        });
    }

    public Task RefundSubscriptionPaymentAsync(
        string subscriptionId, string paymentIntentId, long amountCents, string reason, CancellationToken cancellationToken) =>
        Call(() => _client.V1.Refunds.CreateAsync(
            new RefundCreateOptions
            {
                PaymentIntent = paymentIntentId,
                Amount = amountCents,
                Reason = reason,
                Metadata = new Dictionary<string, string> { [DuplicateMetadata] = subscriptionId }
            },
            new RequestOptions { IdempotencyKey = $"refund-duplicate-{subscriptionId}-{paymentIntentId}" }, cancellationToken));

    public Task RefundCheckoutPaymentAsync(string sessionId, string paymentIntentId, long amountCents, CancellationToken cancellationToken) =>
        Call(() => _client.V1.Refunds.CreateAsync(
            new RefundCreateOptions
            {
                PaymentIntent = paymentIntentId,
                Amount = amountCents,
                Reason = "requested_by_customer",
                Metadata = new Dictionary<string, string> { ["checkout_session"] = sessionId }
            },
            new RequestOptions { IdempotencyKey = $"refund-checkout-{sessionId}" }, cancellationToken));

    private const string DuplicateMetadata = "duplicate_subscription";

    /// <summary>Stripe refuses to end what has ended already, or what it doesn't have. Read it to tell which.</summary>
    private static bool DoneOrGone(StripeException ex) => ex.HttpStatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound;

    public async Task CancelSubscriptionNowAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        if (await CallUnless(() => _client.V1.Subscriptions.CancelAsync(subscriptionId,
                new SubscriptionCancelOptions { InvoiceNow = false, Prorate = false },
                new RequestOptions { IdempotencyKey = $"cancel-duplicate-{subscriptionId}" }, cancellationToken), DoneOrGone) is not null)
            return;
        // Already cancelled is done; anything else is retried.
        var subscription = await CallOrNull(() => _client.V1.Subscriptions.GetAsync(subscriptionId, null, null, cancellationToken));
        if (subscription?.Status is not ("canceled" or "incomplete_expired"))
            throw new BillingProviderException($"Stripe didn't cancel subscription {subscriptionId}, which is {subscription?.Status ?? "missing"}.");
    }

    public async Task<StripeInvoice?> GetInvoiceAsync(string id, CancellationToken cancellationToken)
    {
        var invoice = await CallOrNull(() => _client.V1.Invoices.GetAsync(id,
            new InvoiceGetOptions { Expand = ["payments"] }, null, cancellationToken));
        if (invoice is null)
            return null;
        var lines = invoice.Lines?.Data ?? [];
        if (invoice.Lines?.HasMore == true)
        {
            // A renewal of many items (with metered lines for the period before) can span pages: read them all.
            lines = await Call(async () =>
            {
                var all = new List<InvoiceLineItem>();
                await foreach (var line in _client.V1.Invoices.LineItems.ListAutoPagingAsync(id,
                                   new InvoiceLineItemListOptions { Limit = 100 }, null, cancellationToken))
                    all.Add(line);
                return all;
            });
        }
        var periods = lines.Where(l => l.Parent?.SubscriptionItemDetails is not null && l.Period is not null).ToList();
        return new StripeInvoice(invoice.Id, invoice.Status, invoice.Parent?.SubscriptionDetails?.SubscriptionId,
            periods.Select(l => l.Period.End).ToList(), invoice.BillingReason,
            periods.Where(l => l.Parent.SubscriptionItemDetails.Proration != true).Select(l => l.Period.Start).ToList())
        {
            FullPayment = FullPayment(invoice, lines)
        };
    }

    // A refund of one of several payments, a proration or a mixed invoice does not identify
    // which service rights were refunded. Leave those cases for operator reconciliation.
    internal static PaidSubscriptionInvoice? FullPayment(Invoice invoice, IReadOnlyList<InvoiceLineItem> lines)
    {
        if (invoice.Status != "paid" || invoice.BillingReason is not ("subscription_create" or "subscription_cycle") ||
            invoice.Parent?.SubscriptionDetails?.SubscriptionId is not { Length: > 0 } subscription ||
            invoice.CustomerId is not { Length: > 0 } customer || invoice.Total <= 0 ||
            invoice.AmountPaid != invoice.Total || invoice.AmountDue != invoice.Total || invoice.AmountRemaining != 0 ||
            invoice.Payments is not { HasMore: false, Data: [var payment] } ||
            payment.Status != "paid" || payment.InvoiceId != invoice.Id || payment.AmountPaid != invoice.Total ||
            payment.Currency != invoice.Currency || payment.Payment?.PaymentIntentId is not { Length: > 0 } intent ||
            lines.Count == 0)
            return null;
        var paid = new List<PaidSubscriptionLine>();
        foreach (var line in lines)
        {
            if (line.Parent?.SubscriptionItemDetails is not { Proration: false } details ||
                details.Subscription != subscription || details.SubscriptionItem is not { Length: > 0 } item ||
                line.Pricing?.PriceDetails?.PriceId is not { Length: > 0 } price || line.Period == null ||
                line.Amount < 0 || line.Currency != invoice.Currency)
                return null;
            if (line.Amount == 0)
                continue; // On-demand usage of a period without any.
            if (line.Quantity is not (> 0 and var quantity))
                return null;
            paid.Add(new PaidSubscriptionLine(item, price, quantity, line.Period.Start, line.Period.End));
        }
        return new PaidSubscriptionInvoice(customer, intent, invoice.Currency, invoice.AmountPaid, paid);
    }

    public async Task<StripeCharge?> GetChargeAsync(string id, CancellationToken cancellationToken)
    {
        var charge = await CallOrNull(() => _client.V1.Charges.GetAsync(id,
            new ChargeGetOptions { Expand = ["payment_intent"] }, null, cancellationToken));
        if (charge is null)
            return null;
        var metadata = new Dictionary<string, string>(charge.PaymentIntent?.Metadata ?? new Dictionary<string, string>());
        foreach (var (key, value) in charge.Metadata ?? new Dictionary<string, string>())
            metadata.TryAdd(key, value);
        return new StripeCharge(charge.Id, charge.Amount, charge.AmountRefunded, charge.Currency ?? "usd", charge.PaymentIntentId, metadata)
        {
            CustomerId = charge.CustomerId,
            VerifiedCustomerId = charge is { Paid: true, Captured: true, Disputed: false, Status: "succeeded" } &&
                charge.AmountCaptured == charge.Amount && charge.PaymentIntent is { Status: "succeeded" } intent &&
                intent.LatestChargeId == charge.Id && intent.CustomerId == charge.CustomerId &&
                intent.Currency == charge.Currency && intent.AmountReceived == charge.Amount ? charge.CustomerId : null
        };
    }

    public async Task<StripeDispute?> GetDisputeAsync(string id, CancellationToken cancellationToken)
    {
        var dispute = await CallOrNull(() => _client.V1.Disputes.GetAsync(id, null, null, cancellationToken));
        return dispute is null ? null : new StripeDispute(dispute.Id, dispute.ChargeId, dispute.Amount, dispute.Status);
    }

    public Task<IReadOnlyList<StripeDispute>> ListDisputesAsync(string chargeId, CancellationToken cancellationToken) =>
        Call<IReadOnlyList<StripeDispute>>(async () =>
        {
            var disputes = new List<StripeDispute>();
            await foreach (var dispute in _client.V1.Disputes.ListAutoPagingAsync(
                               new DisputeListOptions { Charge = chargeId, Limit = 100 }, null, cancellationToken))
                disputes.Add(new StripeDispute(dispute.Id, dispute.ChargeId, dispute.Amount, dispute.Status));
            return disputes;
        });

    public async Task<string> CreatePaymentCheckoutAsync(PaymentCheckout checkout, CancellationToken cancellationToken)
    {
        var metadata = new Dictionary<string, string>(checkout.Metadata);
        var session = await Call(() => _client.V1.Checkout.Sessions.CreateAsync(
            new SessionCreateOptions
            {
                Mode = "payment",
                Customer = checkout.CustomerId,
                ClientReferenceId = checkout.WorkspaceId,
                LineItems = [new SessionLineItemOptions { Price = checkout.PriceId, Quantity = 1 }],
                Metadata = metadata,
                PaymentIntentData = new SessionPaymentIntentDataOptions { Metadata = metadata },
                // An invoice per purchase, so it is listed with the others in the customer portal.
                InvoiceCreation = new SessionInvoiceCreationOptions
                {
                    Enabled = true,
                    InvoiceData = new SessionInvoiceCreationInvoiceDataOptions { Metadata = metadata }
                },
                SuccessUrl = checkout.SuccessUrl,
                CancelUrl = checkout.CancelUrl,
                AutomaticTax = checkout.AutomaticTax ? new SessionAutomaticTaxOptions { Enabled = true } : null,
                CustomerUpdate = checkout.AutomaticTax ? new SessionCustomerUpdateOptions { Address = "auto", Name = "auto" } : null
            },
            null,
            cancellationToken));
        return session.Url;
    }

    public async Task<StripeCheckoutSession?> GetCheckoutSessionAsync(string id, CancellationToken cancellationToken)
    {
        var session = await CallOrNull(() => _client.V1.Checkout.Sessions.GetAsync(id, null, null, cancellationToken));
        return session is null
            ? null
            : new StripeCheckoutSession(session.Id, session.Mode, session.Status, session.PaymentStatus, session.ClientReferenceId,
                session.CustomerId, session.SubscriptionId, session.Metadata ?? new Dictionary<string, string>(),
                session.PaymentIntentId, session.AmountTotal, session.Currency);
    }

    public async Task<StripeSubscription?> GetSubscriptionAsync(string id, CancellationToken cancellationToken)
    {
        var subscription = await CallOrNull(() => _client.V1.Subscriptions.GetAsync(id, null, null, cancellationToken));
        return subscription is null ? null : Map(subscription);
    }

    public async Task<StripeSubscription> UpdateSubscriptionAsync(string id, SubscriptionUpdate update, CancellationToken cancellationToken)
    {
        var options = new SubscriptionUpdateOptions
        {
            Items = update.Items.Count == 0 ? null : update.Items.Select(ItemOptions).ToList(),
            ProrationBehavior = update.Items.Count == 0 ? null : update.ProrationBehavior,
            ProrationDate = update.ProrationDate,
            PaymentBehavior = update.ErrorIfIncomplete ? "error_if_incomplete" : null,
            CancelAtPeriodEnd = update.CancelAtPeriodEnd
        };
        var requestOptions = update.IdempotencyKey is null ? null : new RequestOptions { IdempotencyKey = update.IdempotencyKey };
        return Map(await Call(() => _client.V1.Subscriptions.UpdateAsync(id, options, requestOptions, cancellationToken)));
    }

    public async Task<InvoicePreview?> PreviewInvoiceAsync(
        string customerId, string subscriptionId, SubscriptionUpdate? change, bool recurringEstimate, CancellationToken cancellationToken)
    {
        var options = new InvoiceCreatePreviewOptions
        {
            Customer = customerId,
            Subscription = subscriptionId,
            PreviewMode = recurringEstimate ? "recurring" : null,
            SubscriptionDetails = change is null
                ? null
                : new InvoiceSubscriptionDetailsOptions
                {
                    Items = change.Items.Select(i => new InvoiceSubscriptionDetailsItemOptions
                    {
                        Id = i.ItemId,
                        Price = i.PriceId,
                        Quantity = i.Quantity,
                        Deleted = i.Delete ? true : null
                    }).ToList(),
                    ProrationBehavior = recurringEstimate ? null : change.ProrationBehavior,
                    ProrationDate = recurringEstimate ? null : change.ProrationDate ?? _time.GetUtcNow().UtcDateTime
                }
            // No AutomaticTax: the preview follows the subscription, which can be older than Stripe:AutomaticTax.
        };
        return await CallUnless(async () =>
        {
            var invoice = await _client.V1.Invoices.CreatePreviewAsync(options, null, cancellationToken);
            var lines = invoice.Lines?.Data ?? [];
            var incomplete = invoice.Lines is null;
            if (invoice.Lines?.HasMore == true)
            {
                if (string.IsNullOrWhiteSpace(invoice.Id))
                    throw new BillingProviderException("The preview has no identifier for reading all lines.");
                lines = [];
                await foreach (var line in _client.V1.Invoices.LineItems.ListAutoPagingAsync(invoice.Id,
                                   new InvoiceLineItemListOptions { Limit = 100 }, null, cancellationToken))
                    lines.Add(line);
                incomplete = lines.Count == 0;
            }
            return new InvoicePreview(
                invoice.AmountDue,
                lines.Where(IsProration).Sum(l => l.Amount),
                invoice.Currency,
                invoice.NextPaymentAttempt ?? (invoice.PeriodEnd > _time.GetUtcNow().UtcDateTime ? invoice.PeriodEnd : null),
                lines.Select(l => new InvoicePreviewLine(l.Description ?? "", l.Amount, IsProration(l))).ToList(),
                Incomplete: incomplete, BillingReason: invoice.BillingReason);
        }, ex => ex.StripeError?.Code == "invoice_upcoming_none");

        static bool IsProration(InvoiceLineItem line) => line.Parent?.SubscriptionItemDetails?.Proration == true;
    }

    public async Task<IReadOnlyList<StripeInvoiceSummary>> ListInvoicesAsync(string customerId, int limit, CancellationToken cancellationToken)
    {
        var invoices = await Call(() => _client.V1.Invoices.ListAsync(
            new InvoiceListOptions { Customer = customerId, Limit = Math.Clamp(limit, 1, 100) }, null, cancellationToken));
        return invoices.Data
            .Where(i => i.Status is not (null or "draft"))
            .Select(i => new StripeInvoiceSummary(i.Id, i.Number, i.Status, i.Total, i.AmountDue, i.AmountPaid,
                i.Currency ?? "usd", i.Created, i.HostedInvoiceUrl, i.InvoicePdf))
            .ToList();
    }

    public async Task<string> CreatePortalSessionAsync(string customerId, string returnUrl, CancellationToken cancellationToken)
    {
        var session = await Call(() => _client.V1.BillingPortal.Sessions.CreateAsync(
            new global::Stripe.BillingPortal.SessionCreateOptions
            {
                Customer = customerId,
                ReturnUrl = returnUrl,
                Configuration = string.IsNullOrWhiteSpace(_options.PortalConfigurationId) ? null : _options.PortalConfigurationId
            },
            null, cancellationToken));
        return session.Url;
    }

    public async Task ReportMeterEventAsync(
        string eventName, string customerId, long value, string identifier, DateTime timestamp, CancellationToken cancellationToken) =>
        await Call(() => _client.V1.Billing.MeterEvents.CreateAsync(
            new global::Stripe.Billing.MeterEventCreateOptions
            {
                EventName = eventName,
                Identifier = identifier,
                Timestamp = timestamp,
                Payload = new Dictionary<string, string>
                {
                    ["stripe_customer_id"] = customerId,
                    ["value"] = value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                }
            },
            null, cancellationToken));

    public async Task<decimal> GetMeterTotalAsync(
        string meterId, string customerId, DateTime start, DateTime end, CancellationToken cancellationToken)
    {
        var summaries = await Call(() => _client.V1.Billing.Meters.EventSummaries.ListAsync(meterId,
            new global::Stripe.Billing.MeterEventSummaryListOptions { Customer = customerId, StartTime = start, EndTime = end, Limit = 100 },
            null, cancellationToken));
        return summaries.Data.Sum(s => s.AggregatedValue);
    }

    private static SubscriptionItemOptions ItemOptions(SubscriptionItemChange change) =>
        change.Delete
            ? new SubscriptionItemOptions { Id = change.ItemId, Deleted = true }
            : new SubscriptionItemOptions { Id = change.ItemId, Price = change.PriceId, Quantity = change.Quantity };

    private static StripePrice Map(Price price) =>
        new(price.Id, price.LookupKey, price.Currency ?? "usd", price.UnitAmount, price.UnitAmountDecimal, price.Recurring?.Interval,
            price.Recurring?.UsageType == "metered", price.Active, price.Metadata?.GetValueOrDefault("catalog_item"),
            price.Metadata?.GetValueOrDefault("managed_by"), price.ProductId ?? price.Product?.Id,
            price.Recurring?.IntervalCount, price.Recurring?.Meter);

    private static StripeSubscription Map(Subscription subscription)
    {
        if (subscription.Items?.HasMore == true || subscription.Items?.Data.Any(i => i.Price == null) == true)
            throw new BillingProviderException("The subscription item list is incomplete. No local grants were changed.");
        return new(subscription.Id,
            subscription.CustomerId,
            subscription.Status,
            (subscription.Items?.Data ?? [])
                .Where(i => i.Price is not null)
                .Select(i => new StripeSubscriptionItem(i.Id, Map(i.Price), i.Quantity,
                    i.CurrentPeriodStart == default ? null : i.CurrentPeriodStart,
                    i.CurrentPeriodEnd == default ? null : i.CurrentPeriodEnd))
                .ToList(),
            subscription.CancelAtPeriodEnd,
            subscription.CancelAt,
            subscription.Metadata ?? new Dictionary<string, string>(),
            subscription.LatestInvoiceId,
            subscription.EndedAt ?? (subscription.Status is "canceled" or "incomplete_expired" ? subscription.CanceledAt : null));
    }

    private async Task<T> Call<T>(Func<Task<T>> call) where T : class => (await CallUnless(call, _ => false))!;

    private Task<T?> CallOrNull<T>(Func<Task<T>> call) where T : class =>
        CallUnless(call, ex => ex.HttpStatusCode == HttpStatusCode.NotFound || ex.StripeError?.Code == "resource_missing");

    /// <summary>
    /// Every request to Stripe goes through here. A refusal that is <paramref name="expected"/> comes back as null. Any other
    /// one, no connection and no answer within the client's timeout become a <see cref="BillingProviderException"/>.
    /// </summary>
    private async Task<T?> CallUnless<T>(Func<Task<T>> call, Func<StripeException, bool> expected) where T : class
    {
        try
        {
            return await call();
        }
        catch (StripeException ex)
        {
            return expected(ex) ? null : throw Wrap(ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException { InnerException: TimeoutException })
        {
            throw new BillingProviderException("Stripe can't be reached.", inner: ex);
        }
    }

    private BillingProviderException Wrap(StripeException exception)
    {
        var error = exception.StripeError;
        // 3D Secure: with payment_behavior=error_if_incomplete Stripe refuses a payment that needs the customer's
        // authentication, which the account center can't run.
        var authentication = error?.Code is "authentication_required" or "payment_intent_authentication_failure" ||
                             error?.DeclineCode == "authentication_required" ||
                             error?.PaymentIntent?.Status == "requires_action";
        var card = !authentication && error?.Type == "card_error";
        _logger.LogWarning("Stripe request failed: {Status} {Type} {Code} {DeclineCode} {Message}",
            (int)exception.HttpStatusCode, error?.Type, error?.Code, error?.DeclineCode, error?.Message ?? exception.Message);
        return new BillingProviderException(
            card ? error?.Message ?? "The payment was declined." : authentication ? "The payment needs authentication." : "Stripe refused the request.",
            error?.Code, card, exception, authentication);
    }
}
