using System.Collections.Concurrent;
using System.Text.Json;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Stripe;

namespace Accounts.Tests.TestSupport;

/// <summary>
/// An in-memory Stripe for API tests: prices for every lookup key of a catalog, customers, Checkout Sessions,
/// subscriptions with items, previews, the customer portal and meter events. Tests complete checkouts and change
/// subscriptions "in Stripe" with the helpers, then send signed webhook events.
/// </summary>
public sealed class FakeStripe : IBillingGateway
{
    public const string WebhookSecret = "whsec_test_secret";

    private readonly TimeProvider _time;
    private int _ids;

    public FakeStripe(TimeProvider time, BillingCatalog catalog)
    {
        _time = time;
        foreach (var item in catalog.Items.Values)
            Prices[item.Key] = new StripePrice($"price_{item.Key}", item.Key, "usd", item.UnitAmountMicros / 10_000, null,
                item.Interval == Accounts.Domain.Billing.BillingInterval.Yearly ? "year" : "month", false, true, item.Key,
                ProductId: StripePrice.ProductFor(item.Product), IntervalCount: 1);
        foreach (var pack in catalog.CreditPacks.Values)
            Prices[pack.Key] = new StripePrice($"price_{pack.Key}", pack.Key, "usd", pack.PriceMicros / 10_000, null, null, false, true, pack.Key,
                ProductId: StripePrice.ProductFor("credit"));
        if (catalog.OnDemand is { } onDemand)
        {
            foreach (var (interval, key) in onDemand.PriceKeys)
                Prices[key] = new StripePrice($"price_{key}", key, "usd", 1, null,
                    interval == Accounts.Domain.Billing.BillingInterval.Yearly ? "year" : "month", true, true, key,
                    ProductId: StripePrice.ProductFor("on-demand"), IntervalCount: 1, MeterId: "mtr_on_demand");
            MeterId = "mtr_on_demand";
        }
    }

    public ConcurrentDictionary<string, StripePrice> Prices { get; } = new();

    public string? MeterId { get; set; }

    public ConcurrentDictionary<string, string> Customers { get; } = new();

    /// <summary>Each customer's billing name and email, as the customer portal or the API last set them.</summary>
    public ConcurrentDictionary<string, (string? Name, string? Email)> CustomerDetails { get; } = new();

    public List<(string CustomerId, string? Name, string? Email)> CustomerUpdates { get; } = [];

    /// <summary>The next N customer updates fail (Stripe down).</summary>
    public int FailNextCustomerUpdates { get; set; }

    public ConcurrentDictionary<string, StripeCheckoutSession> Sessions { get; } = new();

    public ConcurrentDictionary<string, SubscriptionCheckout> SubscriptionCheckouts { get; } = new();

    public ConcurrentDictionary<string, PaymentCheckout> PaymentCheckouts { get; } = new();

    public ConcurrentDictionary<string, FakeSubscription> Subscriptions { get; } = new();

    /// <summary>Checkout Session ID to when it expires.</summary>
    public ConcurrentDictionary<string, DateTime> SessionExpiry { get; } = new();

    public List<string> ExpiredSessions { get; } = [];

    /// <summary>Subscriptions whose latest payment was refunded.</summary>
    public List<string> RefundedSubscriptions { get; } = [];

    /// <summary>The next N refunds fail (Stripe down).</summary>
    public int FailNextRefunds { get; set; }

    /// <summary>The next N refunds go through, but the answer is lost (a timeout): the caller sees a failure.</summary>
    public int LoseNextRefundResponses { get; set; }

    /// <summary>The next subscription updates go through in Stripe, but their answers are lost.</summary>
    public int LoseNextUpdateResponses { get; set; }

    /// <summary>Refunds by payment intent.</summary>
    public ConcurrentDictionary<string, List<StripeRefund>> Refunds { get; } = new();

    public string CreatedRefundStatus { get; set; } = "succeeded";

    /// <summary>What each subscription's latest invoice charged (cents), as payment intent <c>pi_{subscription}</c>.</summary>
    public const long LatestPaymentCents = 2_000;

    private readonly Dictionary<string, DateTime> _idempotencyKeys = [];
    private readonly ConcurrentDictionary<string, (DateTime At, string Asked, StripeSubscription Answer)> _updateKeys = new();

    /// <summary>The next N cancellations fail.</summary>
    public int FailNextCancels { get; set; }

    public ConcurrentDictionary<string, StripeInvoice> Invoices { get; } = new();

    /// <summary>What <see cref="ListInvoicesAsync"/> answers, by customer, in any order.</summary>
    public ConcurrentDictionary<string, List<StripeInvoiceSummary>> InvoiceHistory { get; } = new();

    public ConcurrentDictionary<string, StripeCharge> Charges { get; } = new();

    public ConcurrentDictionary<string, StripeDispute> Disputes { get; } = new();

    /// <summary>The next subscription update needs 3D Secure.</summary>
    public bool RequireAuthenticationNextUpdate { get; set; }

    public List<(string SubscriptionId, SubscriptionUpdate Update)> Updates { get; } = [];

    public List<(string Identifier, string Customer, long Value, DateTime Timestamp)> MeterEvents { get; } = [];

    public int MeterEventCalls { get; private set; }

    /// <summary>Fail the next N meter event requests (Stripe down).</summary>
    public int FailMeterEvents { get; set; }

    /// <summary>The next subscription update is declined (card error).</summary>
    public bool DeclineNextUpdate { get; set; }

    public int PriceListCalls { get; private set; }

    public sealed class FakeSubscription
    {
        public required string Id { get; init; }
        public required string Customer { get; init; }
        public string Status { get; set; } = "active";
        public List<StripeSubscriptionItem> Items { get; } = [];
        public bool CancelAtPeriodEnd { get; set; }
        public Dictionary<string, string> Metadata { get; init; } = [];
        public DateTime PeriodStart { get; set; }
        public DateTime PeriodEnd { get; set; }

        /// <summary>Stripe's <c>ended_at</c>; set the first time the subscription is read cancelled, unless a test sets it.</summary>
        public DateTime? EndedAt { get; set; }

        /// <summary>
        /// Why Stripe made the latest invoice: <c>subscription_cycle</c> (or the first one), or <c>subscription_update</c>
        /// once an interval change moved the anchor (until the next renewal).
        /// </summary>
        public string LatestInvoiceReason { get; set; } = "subscription_cycle";
    }

    private string NextId(string prefix) => $"{prefix}_{Interlocked.Increment(ref _ids):D4}";

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public Task<IReadOnlyList<StripePrice>> GetPricesAsync(IReadOnlyCollection<string> lookupKeys, CancellationToken cancellationToken)
    {
        PriceListCalls++;
        return Task.FromResult<IReadOnlyList<StripePrice>>(lookupKeys.Where(Prices.ContainsKey).Select(k => Prices[k]).ToList());
    }

    public Task<string?> FindMeterIdAsync(string eventName, CancellationToken cancellationToken) => Task.FromResult(MeterId);

    public Task<string> CreateCustomerAsync(string workspaceId, string name, string? email, CancellationToken cancellationToken)
    {
        var existing = Customers.FirstOrDefault(c => c.Value == workspaceId).Key;
        if (existing is not null)
            return Task.FromResult(existing);
        var id = NextId("cus");
        Customers[id] = workspaceId;
        CustomerDetails[id] = (name, email);
        return Task.FromResult(id);
    }

    public Task<StripeCustomer?> GetCustomerAsync(string customerId, CancellationToken cancellationToken) =>
        Task.FromResult(CustomerDetails.TryGetValue(customerId, out var details)
            ? new StripeCustomer(customerId, details.Name, details.Email, !Customers.ContainsKey(customerId))
            : null);

    public List<string> DeletedCustomers { get; } = [];

    public Task DeleteCustomerAsync(string customerId, CancellationToken cancellationToken)
    {
        if (Customers.TryRemove(customerId, out _))
        {
            lock (DeletedCustomers)
                DeletedCustomers.Add(customerId);
        }
        return Task.CompletedTask;
    }

    public Task UpdateCustomerAsync(string customerId, string? name, string? email, CancellationToken cancellationToken)
    {
        if (FailNextCustomerUpdates > 0)
        {
            FailNextCustomerUpdates--;
            throw new BillingProviderException("Stripe can't be reached.");
        }
        var details = CustomerDetails[customerId];
        CustomerDetails[customerId] = (name ?? details.Name, email ?? details.Email);
        lock (CustomerUpdates)
            CustomerUpdates.Add((customerId, name, email));
        return Task.CompletedTask;
    }

    public Task<StartedCheckout> CreateSubscriptionCheckoutAsync(SubscriptionCheckout checkout, CancellationToken cancellationToken)
    {
        var id = NextId("cs");
        Sessions[id] = new StripeCheckoutSession(id, "subscription", "open", "unpaid", checkout.WorkspaceId, checkout.CustomerId, null,
            new Dictionary<string, string> { ["workspace_id"] = checkout.WorkspaceId });
        SubscriptionCheckouts[id] = checkout;
        SessionExpiry[id] = checkout.ExpiresAt;
        return Task.FromResult(new StartedCheckout(id, $"https://checkout.stripe.test/{id}", checkout.ExpiresAt));
    }

    public Task<bool> ExpireCheckoutSessionAsync(string id, CancellationToken cancellationToken)
    {
        var session = Sessions[id];
        if (session.Status == "open")
        {
            Sessions[id] = session with { Status = "expired" };
            lock (ExpiredSessions)
                ExpiredSessions.Add(id);
            return Task.FromResult(true);
        }
        return Task.FromResult(session.Status == "expired");
    }

    public Task<IReadOnlyList<string>> ListOpenCheckoutSessionsAsync(string customerId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(Sessions.Values
            .Where(s => s.CustomerId == customerId && s.Status == "open" &&
                        (!SessionExpiry.TryGetValue(s.Id, out var expires) || expires > Now))
            .Select(s => s.Id).OrderBy(id => id, StringComparer.Ordinal).ToList());

    /// <summary>Checkout payments refunded by <see cref="RefundCheckoutPaymentAsync"/>: session and payment intent.</summary>
    public List<(string SessionId, string PaymentIntentId)> CheckoutRefunds { get; } = [];

    /// <summary>The Stripe reason of each refund made through <see cref="RefundSubscriptionPaymentAsync"/>, by subscription.</summary>
    public ConcurrentDictionary<string, string> RefundReasons { get; } = new();

    public Task<IReadOnlyList<StripeInvoicePayment>> GetLatestInvoicePaymentsAsync(
        string subscriptionId, DateTime detectedAt, CancellationToken cancellationToken)
    {
        if (!Subscriptions.TryGetValue(subscriptionId, out var subscription) || subscription.PeriodStart > detectedAt)
            throw new BillingProviderException("Reconcile the unwanted subscription's invoice history before refunding.");
        return Task.FromResult<IReadOnlyList<StripeInvoicePayment>>(subscription.Status != "trialing"
            ? [new StripeInvoicePayment($"pi_{subscriptionId}", LatestPaymentCents, "usd")]
            : []);
    }

    public Task<IReadOnlyList<StripeRefund>> ListRefundsAsync(string paymentIntentId, CancellationToken cancellationToken)
    {
        // A test that only sets a charge's refunded amount means one refund that succeeded.
        lock (Refunds)
            return Task.FromResult<IReadOnlyList<StripeRefund>>(Refunds.GetValueOrDefault(paymentIntentId)?.ToList() ??
                Charges.Values.Where(c => c.PaymentIntentId == paymentIntentId && c.AmountRefundedCents > 0)
                    .Select(c => new StripeRefund($"re_{c.Id}", c.AmountRefundedCents, "succeeded", null) { ChargeId = c.Id, Currency = c.Currency })
                    .ToList());
    }

    /// <summary>
    /// Like Stripe: the same idempotency key within 24 hours returns the first answer; after that the request runs
    /// again, and refunding a refunded payment fails (<c>charge_already_refunded</c>).
    /// </summary>
    public Task RefundSubscriptionPaymentAsync(string subscriptionId, string paymentIntentId, long amountCents,
        string reason, CancellationToken cancellationToken)
    {
        if (FailNextRefunds > 0)
        {
            FailNextRefunds--;
            throw new BillingProviderException("Stripe refused the request.");
        }
        lock (Refunds)
        {
            var key = $"refund-duplicate-{subscriptionId}-{paymentIntentId}";
            if (_idempotencyKeys.TryGetValue(key, out var used) && Now - used < TimeSpan.FromHours(24))
                return Task.CompletedTask;
            var refunds = Refunds.GetOrAdd(paymentIntentId, _ => []);
            if (amountCents <= 0 || refunds.Where(r => r.Counts).Sum(r => r.AmountCents) + amountCents > LatestPaymentCents)
                throw new BillingProviderException("Charge has already been refunded.");
            refunds.Add(new StripeRefund(NextId("re"), amountCents, CreatedRefundStatus, subscriptionId)
                { ChargeId = $"ch_{subscriptionId}", Currency = "usd" });
            RefundReasons[subscriptionId] = reason;
            _idempotencyKeys[key] = Now;
            lock (RefundedSubscriptions)
                RefundedSubscriptions.Add(subscriptionId);
            if (LoseNextRefundResponses > 0)
            {
                LoseNextRefundResponses--;
                throw new BillingProviderException("Stripe can't be reached.");
            }
        }
        return Task.CompletedTask;
    }

    public Task RefundCheckoutPaymentAsync(string sessionId, string paymentIntentId, long amountCents, CancellationToken cancellationToken)
    {
        if (FailNextRefunds > 0)
        {
            FailNextRefunds--;
            throw new BillingProviderException("Stripe refused the request.");
        }
        lock (Refunds)
        {
            var key = $"refund-checkout-{sessionId}";
            if (_idempotencyKeys.TryGetValue(key, out var used) && Now - used < TimeSpan.FromHours(24))
                return Task.CompletedTask;
            var charge = Charges.Values.First(c => c.PaymentIntentId == paymentIntentId);
            var refunds = Refunds.GetOrAdd(paymentIntentId, _ => []);
            var total = refunds.Where(r => r.Counts).Sum(r => r.AmountCents) + amountCents;
            if (amountCents <= 0 || total > charge.AmountCents)
                throw new BillingProviderException("Invalid remaining refund amount.");
            refunds.Add(new StripeRefund(NextId("re"), amountCents, CreatedRefundStatus, null)
                { ChargeId = charge.Id, Currency = charge.Currency });
            Charges[charge.Id] = charge with { AmountRefundedCents = total };
            CheckoutRefunds.Add((sessionId, paymentIntentId));
            _idempotencyKeys[key] = Now;
        }
        return Task.CompletedTask;
    }

    public Task CancelSubscriptionNowAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        if (FailNextCancels > 0)
        {
            FailNextCancels--;
            throw new BillingProviderException("Stripe refused the request.");
        }
        Subscriptions[subscriptionId].Status = "canceled";
        return Task.CompletedTask;
    }

    /// <summary>
    /// The invoice <c>in_{subscription}</c>, each subscription's latest, for its current period: paid while it is active
    /// or trialing, open otherwise (unless <see cref="Invoices"/> says otherwise). After an interval change it is the
    /// update's invoice (<see cref="FakeSubscription.LatestInvoiceReason"/>), charging the new period in full.
    /// </summary>
    public Task<StripeInvoice?> GetInvoiceAsync(string id, CancellationToken cancellationToken)
    {
        if (Invoices.TryGetValue(id, out var explicitInvoice))
            return Task.FromResult<StripeInvoice?>(explicitInvoice);
        var subscription = Subscriptions.Values.FirstOrDefault(sub => $"in_{sub.Id}" == id);
        return Task.FromResult(subscription is null
            ? null
            : new StripeInvoice(id, subscription.Status is "active" or "trialing" ? "paid" : "open", subscription.Id, [subscription.PeriodEnd],
                subscription.LatestInvoiceReason, [subscription.PeriodStart]));
    }

    public Task<IReadOnlyList<StripeInvoiceSummary>> ListInvoicesAsync(string customerId, int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<StripeInvoiceSummary>>(InvoiceHistory.GetValueOrDefault(customerId, [])
            .Where(i => i.Status != "draft").OrderByDescending(i => i.Created).Take(limit).ToList());

    public Task<StripeCharge?> GetChargeAsync(string id, CancellationToken cancellationToken) =>
        Task.FromResult(Charges.GetValueOrDefault(id));

    public Task<StripeDispute?> GetDisputeAsync(string id, CancellationToken cancellationToken) =>
        Task.FromResult(Disputes.GetValueOrDefault(id));

    public Task<IReadOnlyList<StripeDispute>> ListDisputesAsync(string chargeId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<StripeDispute>>(Disputes.Values.Where(d => d.ChargeId == chargeId).ToList());

    public Task<string> CreatePaymentCheckoutAsync(PaymentCheckout checkout, CancellationToken cancellationToken)
    {
        var id = NextId("cs");
        Sessions[id] = new StripeCheckoutSession(id, "payment", "open", "unpaid", checkout.WorkspaceId, checkout.CustomerId, null,
            new Dictionary<string, string>(checkout.Metadata));
        PaymentCheckouts[id] = checkout;
        return Task.FromResult($"https://checkout.stripe.test/{id}");
    }

    public Task<StripeCheckoutSession?> GetCheckoutSessionAsync(string id, CancellationToken cancellationToken) =>
        Task.FromResult(Sessions.GetValueOrDefault(id));

    public Task<StripeSubscription?> GetSubscriptionAsync(string id, CancellationToken cancellationToken) =>
        Task.FromResult(Subscriptions.TryGetValue(id, out var subscription) ? Snapshot(subscription) : null);

    public Task<StripeSubscription> UpdateSubscriptionAsync(string id, SubscriptionUpdate update, CancellationToken cancellationToken)
    {
        if (DeclineNextUpdate)
        {
            DeclineNextUpdate = false;
            throw new BillingProviderException("Your card was declined.", "card_declined", cardError: true);
        }
        if (RequireAuthenticationNextUpdate)
        {
            RequireAuthenticationNextUpdate = false;
            throw new BillingProviderException("The payment needs authentication.", "authentication_required", authenticationRequired: true);
        }
        var subscription = Subscriptions[id];
        lock (subscription)
        {
            // Like Stripe: a key used within 24 hours gives the first answer, and only for the same request.
            if (update.IdempotencyKey is not { } key)
                return Task.FromResult(Change());
            var asked = JsonSerializer.Serialize(new { id, update });
            if (_updateKeys.TryGetValue(key, out var used) && Now - used.At < TimeSpan.FromHours(24))
                return used.Asked == asked
                    ? Task.FromResult(used.Answer)
                    : throw new BillingProviderException("Keys for idempotent requests can only be used with the same parameters.", "idempotency_error");
            var answer = Change();
            _updateKeys[key] = (Now, asked, answer);
            if (LoseNextUpdateResponses > 0)
            {
                LoseNextUpdateResponses--;
                throw new BillingProviderException("Stripe can't be reached.");
            }
            return Task.FromResult(answer);
        }

        StripeSubscription Change()
        {
            Updates.Add((id, update));
            foreach (var change in update.Items)
            {
                if (change.Delete)
                {
                    subscription.Items.RemoveAll(i => i.Id == change.ItemId);
                    continue;
                }
                var price = change.PriceId is null ? null : Prices.Values.First(p => p.Id == change.PriceId);
                if (change.ItemId is null)
                {
                    subscription.Items.Add(new StripeSubscriptionItem(NextId("si"), price!, change.Quantity ?? 1, subscription.PeriodStart, subscription.PeriodEnd));
                    continue;
                }
                var index = subscription.Items.FindIndex(i => i.Id == change.ItemId);
                var item = subscription.Items[index];
                subscription.Items[index] = item with { Price = price ?? item.Price, Quantity = change.Quantity ?? item.Quantity };
            }
            if (update.CancelAtPeriodEnd is { } cancel)
                subscription.CancelAtPeriodEnd = cancel;
            // Like Stripe, a change of interval moves the billing anchor to now and starts a new period, whatever
            // the proration behavior.
            if (subscription.Items.FirstOrDefault(i => !i.Price.Metered)?.Price.Interval is { } interval &&
                subscription.PeriodEnd - subscription.PeriodStart is var length &&
                (interval == "year") != (length > TimeSpan.FromDays(40)))
            {
                subscription.PeriodStart = Now;
                subscription.PeriodEnd = interval == "year" ? Now.AddYears(1) : Now.AddMonths(1);
                subscription.LatestInvoiceReason = "subscription_update";
            }
            return Snapshot(subscription);
        }
    }

    public Func<InvoicePreview, InvoicePreview?>? AdjustPreview { get; set; }
    public SubscriptionUpdate? LastPreviewChange { get; private set; }

    public Task<InvoicePreview?> PreviewInvoiceAsync(
        string customerId, string subscriptionId, SubscriptionUpdate? change, bool recurringEstimate, CancellationToken cancellationToken)
    {
        LastPreviewChange = change;
        var subscription = Subscriptions[subscriptionId];
        if (subscription.CancelAtPeriodEnd)
            return Task.FromResult<InvoicePreview?>(null);
        var current = Total(subscription.Items);
        var after = subscription.Items.ToList();
        foreach (var c in change?.Items ?? [])
        {
            if (c.Delete)
                after.RemoveAll(i => i.Id == c.ItemId);
            else if (c.ItemId is null)
                after.Add(new StripeSubscriptionItem("new", Prices.Values.First(p => p.Id == c.PriceId), c.Quantity ?? 1, null, null));
            else
            {
                var index = after.FindIndex(i => i.Id == c.ItemId);
                after[index] = after[index] with
                {
                    Price = c.PriceId is null ? after[index].Price : Prices.Values.First(p => p.Id == c.PriceId),
                    Quantity = c.Quantity ?? after[index].Quantity
                };
            }
        }
        var next = Total(after);
        // Half the current period remains. A switch of interval starts a new period
        // immediately, so the charge includes that period and a credit for unused time.
        var immediate = change is not null && !recurringEstimate;
        var reset = immediate && subscription.Items.First(i => !i.Price.Metered).Price.Interval !=
            after.First(i => !i.Price.Metered).Price.Interval;
        var proration = !immediate ? 0 : reset ? -current / 2 : (next - current) / 2;
        var lines = new List<InvoicePreviewLine>();
        if (!immediate || reset)
            lines.Add(new InvoicePreviewLine("Renewal", next, false));
        if (proration != 0)
            lines.Add(new InvoicePreviewLine("Remaining time", proration, true));
        var result = new InvoicePreview(lines.Sum(l => l.AmountCents), proration, "usd",
            immediate ? null : subscription.PeriodEnd, lines);
        return Task.FromResult<InvoicePreview?>(AdjustPreview is null ? result : AdjustPreview(result));

        static long Total(IEnumerable<StripeSubscriptionItem> items) =>
            items.Where(i => !i.Price.Metered).Sum(i => (i.Price.UnitAmountCents ?? 0) * i.Quantity);
    }

    public Task<string> CreatePortalSessionAsync(string customerId, string returnUrl, CancellationToken cancellationToken) =>
        Task.FromResult($"https://billing.stripe.test/p/{customerId}?return={Uri.EscapeDataString(returnUrl)}");

    public Task ReportMeterEventAsync(
        string eventName, string customerId, long value, string identifier, DateTime timestamp, CancellationToken cancellationToken)
    {
        MeterEventCalls++;
        if (FailMeterEvents > 0)
        {
            FailMeterEvents--;
            throw new BillingProviderException("Stripe can't be reached.");
        }
        lock (MeterEvents)
        {
            if (MeterEvents.All(e => e.Identifier != identifier)) // Stripe drops duplicate identifiers
                MeterEvents.Add((identifier, customerId, value, timestamp));
        }
        return Task.CompletedTask;
    }

    public Task<decimal> GetMeterTotalAsync(string meterId, string customerId, DateTime start, DateTime end, CancellationToken cancellationToken)
    {
        lock (MeterEvents)
            return Task.FromResult((decimal)MeterEvents.Where(e => e.Customer == customerId && e.Timestamp >= start && e.Timestamp < end).Sum(e => e.Value));
    }

    // --- Helpers for tests: what a customer or Stripe does ---

    /// <summary>The customer pays a subscription Checkout Session: Stripe creates the subscription.</summary>
    public FakeSubscription CompleteSubscriptionCheckout(string sessionId)
    {
        if (Sessions[sessionId].Status != "open")
            throw new InvalidOperationException($"Checkout Session {sessionId} is {Sessions[sessionId].Status}.");
        var checkout = SubscriptionCheckouts[sessionId];
        var subscription = new FakeSubscription
        {
            Id = NextId("sub"),
            Customer = checkout.CustomerId,
            Metadata = new Dictionary<string, string> { ["workspace_id"] = checkout.WorkspaceId },
            PeriodStart = Now
        };
        foreach (var line in checkout.Lines)
        {
            var price = Prices.Values.First(p => p.Id == line.PriceId);
            subscription.PeriodEnd = price.Interval == "year" ? Now.AddYears(1) : Now.AddMonths(1);
            subscription.Items.Add(new StripeSubscriptionItem(NextId("si"), price, line.Quantity ?? 1, null, null));
        }
        Subscriptions[subscription.Id] = subscription;
        Sessions[sessionId] = Sessions[sessionId] with { Status = "complete", PaymentStatus = "paid", SubscriptionId = subscription.Id };
        return subscription;
    }

    /// <summary>The customer pays a credit pack's session; returns the charge (its payment intent carries the session's metadata).</summary>
    public StripeCharge CompletePaymentCheckout(string sessionId, string paymentStatus = "paid")
    {
        var checkout = PaymentCheckouts[sessionId];
        var price = Prices.Values.First(p => p.Id == checkout.PriceId);
        var charge = new StripeCharge(NextId("ch"), price.UnitAmountCents ?? 0, 0, "usd", NextId("pi"),
            new Dictionary<string, string>(checkout.Metadata));
        Charges[charge.Id] = charge;
        Sessions[sessionId] = Sessions[sessionId] with
        {
            Status = "complete", PaymentStatus = paymentStatus, PaymentIntentId = charge.PaymentIntentId,
            AmountTotalCents = charge.AmountCents, Currency = charge.Currency
        };
        return charge;
    }

    /// <summary>Stripe renews the subscription: the next period starts.</summary>
    public void Renew(FakeSubscription subscription)
    {
        var length = subscription.PeriodEnd - subscription.PeriodStart;
        subscription.PeriodStart = subscription.PeriodEnd;
        subscription.PeriodEnd = length > TimeSpan.FromDays(40) ? subscription.PeriodEnd.AddYears(1) : subscription.PeriodEnd.AddMonths(1);
        subscription.LatestInvoiceReason = "subscription_cycle";
    }

    public static string SessionIdFrom(string url) => url[(url.LastIndexOf('/') + 1)..];

    private StripeSubscription Snapshot(FakeSubscription s)
    {
        lock (s)
        {
            if (s.Status is "canceled" or "incomplete_expired")
                s.EndedAt ??= Now;
            return new StripeSubscription(s.Id, s.Customer, s.Status,
                s.Items.Select(i => i with { CurrentPeriodStart = s.PeriodStart, CurrentPeriodEnd = s.PeriodEnd }).ToList(),
                s.CancelAtPeriodEnd, null, new Dictionary<string, string>(s.Metadata), LatestInvoiceId: $"in_{s.Id}", EndedAt: s.EndedAt);
        }
    }

    // --- Webhook events ---

    /// <summary>A signed webhook request body and <c>Stripe-Signature</c> header, as Stripe sends them.</summary>
    public static (string Payload, string Signature) Event(
        string id, string type, object dataObject, TimeProvider time, string secret = WebhookSecret, TimeSpan? age = null, bool live = false)
    {
        var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id,
            ["object"] = "event",
            ["api_version"] = Accounts.Infrastructure.Stripe.StripeApi.Version,
            ["created"] = time.GetUtcNow().ToUnixTimeSeconds(),
            ["livemode"] = live,
            ["pending_webhooks"] = 1,
            ["type"] = type,
            ["data"] = new Dictionary<string, object?> { ["object"] = dataObject }
        });
        var timestamp = (time.GetUtcNow() - (age ?? TimeSpan.Zero)).ToUnixTimeSeconds();
        return (payload, EventUtility.GenerateSignatureHeader(payload, secret, timestamp));
    }
}
