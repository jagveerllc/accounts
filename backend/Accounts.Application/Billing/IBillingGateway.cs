using System.Security.Cryptography;
using System.Text.Json;

namespace Accounts.Application.Billing;

/// <summary>A Stripe price, as the runtime needs it.</summary>
/// <param name="UnitAmountCents">Per unit (seat) per interval; null for prices without a fixed amount.</param>
/// <param name="Interval"><c>month</c> or <c>year</c> for recurring prices, null for one-time prices.</param>
/// <param name="CatalogItem">The <c>catalog_item</c> metadata the bootstrap sets (kept when a lookup key moves to a new price).</param>
public sealed record StripePrice(
    string Id, string? LookupKey, string Currency, long? UnitAmountCents, decimal? UnitAmountDecimal, string? Interval,
    bool Metered, bool Active, string? CatalogItem, string? ManagedBy = null,
    string? ProductId = null, long? IntervalCount = null, string? MeterId = null)
{
    public static string ProductFor(string product, string? installationId = null) =>
        installationId == null ? "jagveer_" + product.Replace('-', '_') : $"accounts.{installationId}.{product}";
}

public sealed record StripeSubscriptionItem(
    string Id, StripePrice Price, long Quantity, DateTime? CurrentPeriodStart, DateTime? CurrentPeriodEnd);

/// <param name="EndedAt">When a cancelled or expired subscription ended (<c>ended_at</c>).</param>
public sealed record StripeSubscription(
    string Id, string CustomerId, string Status, IReadOnlyList<StripeSubscriptionItem> Items, bool CancelAtPeriodEnd,
    DateTime? CancelAt, IReadOnlyDictionary<string, string> Metadata, string? LatestInvoiceId = null, DateTime? EndedAt = null);

/// <summary>A charge, with its payment intent's metadata (credit packs carry <c>workspace_id</c> and <c>credit_micros</c>).</summary>
public sealed record StripeCharge(
    string Id, long AmountCents, long AmountRefundedCents, string Currency, string? PaymentIntentId,
    IReadOnlyDictionary<string, string> Metadata)
{
    public string? CustomerId { get; init; }

    /// <summary>Populated only for an undisputed captured charge bound to the customer's payment intent.</summary>
    public string? VerifiedCustomerId { get; init; }
}

public sealed record PaidSubscriptionLine(string ItemId, string PriceId, long Quantity, DateTime Start, DateTime End);

/// <summary>One successful payment of the entire invoice with no prorations or unrelated charges.</summary>
public sealed record PaidSubscriptionInvoice(string CustomerId, string PaymentIntentId, string Currency,
    long AmountCents, IReadOnlyList<PaidSubscriptionLine> Lines);

public sealed record StripeDispute(string Id, string ChargeId, long AmountCents, string Status);

/// <param name="ServiceEnds">The ends of the subscription service periods its lines bill for.</param>
/// <param name="BillingReason">
/// Why Stripe made it: <c>subscription_create</c>, <c>subscription_cycle</c> (a renewal), <c>subscription_update</c>
/// (prorations, or a moved billing anchor), <c>manual</c>, ...
/// </param>
/// <param name="PeriodStarts">The starts of its subscription lines that aren't prorations (periods charged in full).</param>
public sealed record StripeInvoice(
    string Id, string Status, string? SubscriptionId, IReadOnlyList<DateTime> ServiceEnds, string? BillingReason = null,
    IReadOnlyList<DateTime>? PeriodStarts = null)
{
    public PaidSubscriptionInvoice? FullPayment { get; init; }

    /// <summary>
    /// How far this invoice pays subscription <paramref name="subscriptionId"/>, whose current period starts at
    /// <paramref name="periodStart"/>: its latest service period end, if it is paid and pays for a whole period. That is
    /// the first invoice, a renewal, or an update that moved the billing anchor (an interval change) and charged the
    /// period starting then in full. Prorations and manual invoices never do. Null otherwise.
    /// </summary>
    public DateTime? PaidThrough(string subscriptionId, DateTime? periodStart) =>
        Status == "paid" && SubscriptionId == subscriptionId && ServiceEnds.Count > 0 &&
        (BillingReason is "subscription_cycle" or "subscription_create" ||
         BillingReason == "subscription_update" && periodStart is { } start &&
         (PeriodStarts ?? []).Any(s => (s - start).Duration() < TimeSpan.FromMinutes(1)))
            ? ServiceEnds.Max()
            : null;
}

/// <summary>An invoice in the customer's history (never a draft).</summary>
/// <param name="HostedUrl">Stripe's page for the invoice (pay or download), when it has one.</param>
public sealed record StripeInvoiceSummary(
    string Id, string? Number, string Status, long TotalCents, long AmountDueCents, long AmountPaidCents, string Currency,
    DateTime Created, string? HostedUrl, string? PdfUrl);

/// <summary>A paid payment of an invoice.</summary>
public sealed record StripeInvoicePayment(string PaymentIntentId, long AmountCents, string Currency);

/// <param name="DuplicateSubscriptionId">The <c>duplicate_subscription</c> metadata the control plane's refunds carry.</param>
public sealed record StripeRefund(string Id, long AmountCents, string Status, string? DuplicateSubscriptionId)
{
    public string? ChargeId { get; init; }
    public string? Currency { get; init; }

    /// <summary>Done or on its way (<c>pending</c>, <c>requires_action</c>, <c>succeeded</c>); failed and canceled ones don't count.</summary>
    public bool Counts => Status is not ("failed" or "canceled");
}

/// <summary>A customer's billing name and email (what invoices and receipts carry); <see cref="Deleted"/> once deleted.</summary>
public sealed record StripeCustomer(string Id, string? Name, string? Email, bool Deleted);

/// <summary>A new Checkout Session: its ID, page and when it expires.</summary>
public sealed record StartedCheckout(string Id, string Url, DateTime ExpiresAt);

/// <param name="PaymentIntentId">A payment-mode session's payment (credit packs), once paid.</param>
public sealed record StripeCheckoutSession(
    string Id, string Mode, string? Status, string? PaymentStatus, string? ClientReferenceId, string? CustomerId,
    string? SubscriptionId, IReadOnlyDictionary<string, string> Metadata, string? PaymentIntentId = null,
    long? AmountTotalCents = null, string? Currency = null);

public sealed record CheckoutLine(string PriceId, long? Quantity);

public sealed record SubscriptionCheckout(
    string CustomerId, string WorkspaceId, IReadOnlyList<CheckoutLine> Lines, string SuccessUrl, string CancelUrl,
    bool AutomaticTax, string IdempotencyKey, DateTime ExpiresAt);

public sealed record PaymentCheckout(
    string CustomerId, string WorkspaceId, string PriceId, IReadOnlyDictionary<string, string> Metadata, string SuccessUrl,
    string CancelUrl, bool AutomaticTax);

/// <summary>One change to a subscription item: update (<see cref="ItemId"/>), add (no ID) or delete.</summary>
public sealed record SubscriptionItemChange(string? ItemId, string? PriceId, long? Quantity, bool Delete = false);

/// <param name="ProrationBehavior"><c>always_invoice</c>, <c>create_prorations</c> or <c>none</c>.</param>
/// <param name="ErrorIfIncomplete">Refuse the change when its invoice can't be paid at once (upgrades).</param>
public sealed record SubscriptionUpdate(
    IReadOnlyList<SubscriptionItemChange> Items, string ProrationBehavior, bool ErrorIfIncomplete = false,
    bool? CancelAtPeriodEnd = null, string? IdempotencyKey = null, DateTime? ProrationDate = null)
{
    /// <summary>
    /// The update with an idempotency key made of <paramref name="prefix"/> (who asks, and for which occasion) and a
    /// hash of what it asks and of the items it starts from. For a day, Stripe refuses a key used with other parameters
    /// and only repeats the first answer to the same ones, so each different step needs a key of its own.
    /// </summary>
    public SubscriptionUpdate WithKey(string prefix, StripeSubscription from) => this with
    {
        IdempotencyKey = $"{prefix}-{Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Update = this with { IdempotencyKey = null },
            From = from.Items.OrderBy(i => i.Id, StringComparer.Ordinal).Select(i => new { i.Id, Price = i.Price.Id, i.Quantity })
        })))[..16]}"
    };
}

public sealed record InvoicePreviewLine(string Description, long AmountCents, bool Proration);

/// <param name="AmountDueCents">What the invoice would charge.</param>
/// <param name="ProrationCents">The proration part of it (immediate changes).</param>
/// <param name="NextPaymentAt">When the invoice would be charged (the renewal), when known.</param>
public sealed record InvoicePreview(
    long AmountDueCents, long ProrationCents, string Currency, DateTime? NextPaymentAt, IReadOnlyList<InvoicePreviewLine> Lines, bool Incomplete = false,
    string? BillingReason = null);

/// <summary>
/// Everything the control plane asks Stripe about workspaces' plans, credit and usage. The creator marketplace has its
/// own client (<c>MarketplaceStripe</c>); nothing else in the solution calls Stripe.
/// Implementations throw <see cref="BillingProviderException"/> on errors and return null for missing objects.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<StripePrice>> GetPricesAsync(IReadOnlyCollection<string> lookupKeys, CancellationToken cancellationToken);

    /// <summary>The active billing meter with this <c>event_name</c>, or null.</summary>
    Task<string?> FindMeterIdAsync(string eventName, CancellationToken cancellationToken);

    /// <summary>Creates the workspace's customer (metadata <c>workspace_id</c>). Idempotent per workspace, name and email for a day.</summary>
    Task<string> CreateCustomerAsync(string workspaceId, string name, string? email, CancellationToken cancellationToken);

    Task<StripeCustomer?> GetCustomerAsync(string customerId, CancellationToken cancellationToken);

    /// <summary>Sets the customer's name and/or email (null leaves one as it is).</summary>
    Task UpdateCustomerAsync(string customerId, string? name, string? email, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the customer for good: its details and payment methods (its invoices and payments stay). Deleting a
    /// deleted or missing customer succeeds.
    /// </summary>
    Task DeleteCustomerAsync(string customerId, CancellationToken cancellationToken);

    Task<StartedCheckout> CreateSubscriptionCheckoutAsync(SubscriptionCheckout checkout, CancellationToken cancellationToken);

    /// <summary>Expires an open Checkout Session. False when it completed; true when it is expired (now or before).</summary>
    Task<bool> ExpireCheckoutSessionAsync(string id, CancellationToken cancellationToken);

    /// <summary>The IDs of the customer's open Checkout Sessions (subscriptions and credit packs).</summary>
    Task<IReadOnlyList<string>> ListOpenCheckoutSessionsAsync(string customerId, CancellationToken cancellationToken);

    /// <returns>The Checkout page URL.</returns>
    Task<string> CreatePaymentCheckoutAsync(PaymentCheckout checkout, CancellationToken cancellationToken);

    Task<StripeCheckoutSession?> GetCheckoutSessionAsync(string id, CancellationToken cancellationToken);

    Task<StripeSubscription?> GetSubscriptionAsync(string id, CancellationToken cancellationToken);

    Task<StripeSubscription> UpdateSubscriptionAsync(string id, SubscriptionUpdate update, CancellationToken cancellationToken);

    /// <summary>The unwanted subscription's payments. A later invoice requires manual reconciliation.</summary>
    Task<IReadOnlyList<StripeInvoicePayment>> GetLatestInvoicePaymentsAsync(
        string subscriptionId, DateTime detectedAt, CancellationToken cancellationToken);

    /// <summary>The refunds of a payment intent.</summary>
    Task<IReadOnlyList<StripeRefund>> ListRefundsAsync(string paymentIntentId, CancellationToken cancellationToken);

    /// <summary>
    /// Refunds what's left of an unwanted subscription's payment (metadata <c>duplicate_subscription</c>) with Stripe's
    /// <paramref name="reason"/> (<c>duplicate</c>, <c>requested_by_customer</c>). Stripe's idempotency key only lasts
    /// 24 hours, so callers check <see cref="ListRefundsAsync"/> first.
    /// </summary>
    Task RefundSubscriptionPaymentAsync(string subscriptionId, string paymentIntentId, long amountCents, string reason,
        CancellationToken cancellationToken);

    /// <summary>
    /// Refunds the remaining amount of a Checkout Session's payment (reason <c>requested_by_customer</c>, metadata
    /// <c>checkout_session</c>): a credit pack paid for a workspace that was deleted meanwhile. Callers check
    /// <see cref="ListRefundsAsync"/> first.
    /// </summary>
    Task RefundCheckoutPaymentAsync(string sessionId, string paymentIntentId, long amountCents, CancellationToken cancellationToken);

    /// <summary>Cancels a subscription at once (no proration, no final invoice). Cancelling a cancelled one succeeds.</summary>
    Task CancelSubscriptionNowAsync(string subscriptionId, CancellationToken cancellationToken);

    Task<StripeInvoice?> GetInvoiceAsync(string id, CancellationToken cancellationToken);

    Task<StripeCharge?> GetChargeAsync(string id, CancellationToken cancellationToken);

    Task<StripeDispute?> GetDisputeAsync(string id, CancellationToken cancellationToken);

    /// <summary>All current disputes for one charge, including closed disputes, across every page.</summary>
    Task<IReadOnlyList<StripeDispute>> ListDisputesAsync(string chargeId, CancellationToken cancellationToken);

    /// <summary>
    /// The invoice a subscription would get: the next invoice without <paramref name="change"/>; with it, the next
    /// invoice including the change's prorations (<see cref="InvoicePreview.ProrationCents"/>), or with
    /// <paramref name="recurringEstimate"/> the recurring bill after the change (no prorations). Null when there is no
    /// upcoming invoice (the subscription ends).
    /// </summary>
    Task<InvoicePreview?> PreviewInvoiceAsync(
        string customerId, string subscriptionId, SubscriptionUpdate? change, bool recurringEstimate, CancellationToken cancellationToken);

    /// <summary>The customer's latest invoices, newest first, at most <paramref name="limit"/>, without drafts.</summary>
    Task<IReadOnlyList<StripeInvoiceSummary>> ListInvoicesAsync(string customerId, int limit, CancellationToken cancellationToken);

    /// <returns>The customer portal URL.</returns>
    Task<string> CreatePortalSessionAsync(string customerId, string returnUrl, CancellationToken cancellationToken);

    Task ReportMeterEventAsync(
        string eventName, string customerId, long value, string identifier, DateTime timestamp, CancellationToken cancellationToken);

    /// <summary>The meter's total for a customer in <c>[start, end)</c> (minute boundaries).</summary>
    Task<decimal> GetMeterTotalAsync(
        string meterId, string customerId, DateTime start, DateTime end, CancellationToken cancellationToken);
}

/// <summary>Stripe refused a request or couldn't be reached. The API answers 502 <c>billing-unavailable</c>, or 402 for card errors.</summary>
public sealed class BillingProviderException : Exception
{
    public BillingProviderException(
        string message, string? code = null, bool cardError = false, Exception? inner = null, bool authenticationRequired = false,
        bool refused = false)
        : base(message, inner)
    {
        Refused = refused;
        Code = code;
        CardError = cardError;
        AuthenticationRequired = authenticationRequired;
    }

    /// <summary>Stripe's error code, when it gave one.</summary>
    public string? Code { get; }

    /// <summary>
    /// Stripe answered that it didn't do what was asked, so nothing happened there. False when that isn't known (no
    /// answer, or one that says to try again). Only the marketplace's client sets it.
    /// </summary>
    public bool Refused { get; }

    /// <summary>The payment method was declined.</summary>
    public bool CardError { get; }

    /// <summary>The bank asks the customer to authenticate the payment (3D Secure), which the account center can't do.</summary>
    public bool AuthenticationRequired { get; }
}
