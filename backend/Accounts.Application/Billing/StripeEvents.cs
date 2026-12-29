using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Usage;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Usage;
using Jagveer.Platform.Runtime.Hosting;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Billing;

/// <summary>
/// A verified Stripe event, reduced to what the handler needs. The objects themselves are always re-read from
/// Stripe; the payload only says which ones and, as a hint, which workspace (metadata <c>workspace_id</c>, the Checkout
/// Session's <c>client_reference_id</c>).
/// </summary>
/// <param name="ObjectId">The event's <c>data.object.id</c>.</param>
/// <param name="SubscriptionId">The subscription the object belongs to (an invoice's or a Checkout Session's).</param>
public sealed record StripeEventInfo(
    string Id, string Type, string? ObjectId, string? CustomerId, string? SubscriptionId, string? WorkspaceId)
{
    public Guid? MarketOrder { get; init; }
    public string? Installation { get; init; }
    public string? Charge { get; init; }
    public bool Live { get; init; }
    public bool ConnectedAccount { get; init; }
}

public interface IMarketEventRouter
{
    Task<bool> EnqueueAsync(StripeEventInfo notification, CancellationToken ct);
}

/// <summary>
/// Handles one Stripe webhook event, once (by event ID): subscription changes update the workspace's billing row,
/// paid credit packs add credit, refunded or disputed ones take it back. Returns the outcome stored with the event.
/// </summary>
public sealed record HandleStripeEventCommand(StripeEventInfo Event) : IRequest<string>;

public sealed class HandleStripeEventCommandHandler : IRequestHandler<HandleStripeEventCommand, string>
{
    /// <summary>The events the endpoint handles; the Stripe webhook endpoint should send these.</summary>
    public static readonly IReadOnlyList<string> HandledTypes =
    [
        "checkout.session.completed",
        "checkout.session.expired",
        "checkout.session.async_payment_failed",
        "checkout.session.async_payment_succeeded",
        "customer.subscription.created",
        "customer.subscription.updated",
        "customer.subscription.deleted",
        "customer.subscription.trial_will_end",
        "invoice.paid",
        "invoice.payment_failed",
        "charge.refunded",
        "refund.updated",
        "refund.failed",
        "charge.dispute.updated",
        "charge.dispute.funds_reinstated",
        "charge.dispute.created",
        "charge.dispute.closed"
    ];

    private readonly IMarketEventRouter? _market;
    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly SubscriptionSync _sync;
    private readonly LedgerGrants _grants;
    private readonly DuplicateResolver _duplicates;
    private readonly DeletedWorkspaceSubscriptions _deleted;
    private readonly IUsagePeriodProvider _periods;
    private readonly BillingOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<HandleStripeEventCommandHandler> _logger;

    public HandleStripeEventCommandHandler(
        IAccountsDbContext db, IBillingGateway gateway, SubscriptionSync sync, LedgerGrants grants, DuplicateResolver duplicates,
        DeletedWorkspaceSubscriptions deleted, IUsagePeriodProvider periods, IOptions<BillingOptions> options, TimeProvider time,
        ILogger<HandleStripeEventCommandHandler> logger, IMarketEventRouter? market = null)
    {
        _market = market;
        _db = db;
        _gateway = gateway;
        _sync = sync;
        _grants = grants;
        _duplicates = duplicates;
        _deleted = deleted;
        _periods = periods;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task<string> Handle(HandleStripeEventCommand request, CancellationToken cancellationToken)
    {
        var e = request.Event;
        BillingRules.EnsureEnabled(_options);
        // No marketplace order or Connect account can participate in workspace duplicate resolution.
        if (e.ConnectedAccount) return "ignored";
        if (_market != null && await _market.EnqueueAsync(e, cancellationToken)) return "marketplace";
        if (e.MarketOrder != null) return "ignored";
        if (await IsProcessedAsync(e.Id, cancellationToken))
            return "duplicate";

        try
        {
            var outcome = e.Type switch
            {
                "checkout.session.expired" => await ExpiredCheckoutAsync(e, cancellationToken),
                "checkout.session.completed" or "checkout.session.async_payment_succeeded" => await CheckoutAsync(e, cancellationToken),
                "customer.subscription.created" or "customer.subscription.updated" or "customer.subscription.deleted" =>
                    await SubscriptionAsync(e, e.ObjectId, null, cancellationToken),
                "invoice.paid" or "invoice.payment_failed" => e.SubscriptionId is null
                    ? await RecordAsync(e, "ignored", cancellationToken) // a one-time invoice (credit pack)
                    : await SubscriptionAsync(e, e.SubscriptionId, null, cancellationToken, e.Type == "invoice.paid" ? e.ObjectId : null),
                "customer.subscription.trial_will_end" => await TrialWillEndAsync(e, cancellationToken),
                "charge.refunded" => await ReversalAsync(e, e.ObjectId, null, cancellationToken),
                "refund.updated" or "refund.failed" when e.Charge != null => await ReversalAsync(e, e.Charge, null, cancellationToken),
                "charge.dispute.created" or "charge.dispute.updated" or "charge.dispute.funds_reinstated" or "charge.dispute.closed" =>
                    await ReversalAsync(e, null, e.ObjectId, cancellationToken),
                _ => await RecordAsync(e, "ignored", cancellationToken)
            };
            _logger.LogInformation("Stripe event {EventId} ({Type}): {Outcome}", e.Id, e.Type, outcome);
            return outcome;
        }
        catch (DbUpdateException ex) when (Persistence.IsUniqueViolation(ex))
        {
            // The same event was handled concurrently (a redelivery racing the first delivery).
            _db.ClearChanges();
            if (await IsProcessedAsync(e.Id, cancellationToken))
                return "duplicate";
            throw;
        }
    }

    private Task<bool> IsProcessedAsync(string eventId, CancellationToken cancellationToken) =>
        _db.ProcessedStripeEvents.AsNoTracking().AnyAsync(p => p.EventId == eventId, cancellationToken);

    private async Task<string> RecordAsync(StripeEventInfo e, string outcome, CancellationToken cancellationToken)
    {
        _db.ProcessedStripeEvents.Add(ProcessedStripeEvent.Create(e.Id, e.Type, outcome, Now));
        await _db.SaveChangesAsync(cancellationToken);
        return outcome;
    }

    private async Task<string> TrialWillEndAsync(StripeEventInfo e, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Trial of subscription {SubscriptionId} (workspace {WorkspaceId}) ends soon", e.ObjectId, e.WorkspaceId);
        return await RecordAsync(e, "logged", cancellationToken);
    }

    private async Task<string> ExpiredCheckoutAsync(StripeEventInfo e, CancellationToken ct)
    {
        var session = e.ObjectId == null ? null : await _gateway.GetCheckoutSessionAsync(e.ObjectId, ct);
        if (session is not { Mode: "subscription", Status: "expired", ClientReferenceId: { } workspace } ||
            session.Id != e.ObjectId || !await _db.WorkspaceBillings.AsNoTracking()
                .AnyAsync(b => b.WorkspaceId == workspace && b.CheckoutSessionId == session.Id, ct))
            return await RecordAsync(e, "ignored", ct);
        return await _db.WithLockedBillingAsync(workspace, async billing =>
        {
            if (await IsProcessedAsync(e.Id, ct)) return "duplicate";
            return await RecordAsync(e, AbandonedCheckout.Clear(billing, session) ? "checkout-expired" : "ignored", ct);
        }, ct);
    }

    private async Task<string> CheckoutAsync(StripeEventInfo e, CancellationToken cancellationToken)
    {
        var session = e.ObjectId is null ? null : await _gateway.GetCheckoutSessionAsync(e.ObjectId, cancellationToken);
        if (session is null)
            return await RecordAsync(e, "session-not-found", cancellationToken);
        var workspaceId = session.ClientReferenceId ?? session.Metadata.GetValueOrDefault("workspace_id");
        return session.Mode switch
        {
            "subscription" when session.SubscriptionId is not null =>
                await SubscriptionAsync(e with { WorkspaceId = workspaceId, CustomerId = session.CustomerId }, session.SubscriptionId,
                    session.Id, cancellationToken, paidSession: session.PaymentStatus == "paid"),
            "payment" => await CreditAsync(e, session, workspaceId, cancellationToken),
            _ => await RecordAsync(e, "ignored", cancellationToken)
        };
    }

    /// <param name="completedSessionId">The Checkout Session that created the subscription, which is no longer open.</param>
    /// <param name="paidInvoiceId">
    /// An <c>invoice.paid</c> event's invoice: a first or renewal invoice moves the paid-through period; prorations and
    /// manual invoices don't, since they don't pay for the period.
    /// </param>
    /// <param name="paidSession">The Checkout Session paid the first period.</param>
    private async Task<string> SubscriptionAsync(
        StripeEventInfo e, string? subscriptionId, string? completedSessionId, CancellationToken cancellationToken,
        string? paidInvoiceId = null, bool paidSession = false)
    {
        if (subscriptionId is null)
            return await RecordAsync(e, "ignored", cancellationToken);
        var workspaceId = await ResolveWorkspaceAsync(e.WorkspaceId, subscriptionId, e.CustomerId, cancellationToken);
        if (workspaceId is null)
        {
            _logger.LogWarning("Stripe event {EventId} ({Type}) is for subscription {SubscriptionId} of no known workspace",
                e.Id, e.Type, subscriptionId);
            return await RecordAsync(e, "unknown-workspace", cancellationToken);
        }

        var outcome = await _db.WithLockedBillingAsync(workspaceId, async billing =>
        {
            if (await IsProcessedAsync(e.Id, cancellationToken))
                return "duplicate";
            // A deleted workspace gets no new subscription, and its own one doesn't renew (DeletedWorkspaceSubscriptions).
            var result = billing.StripeCustomerId is null
                ? "unknown-customer"
                : await IsDeletedAsync(workspaceId, cancellationToken)
                    ? await _deleted.SyncAsync(billing, subscriptionId, cancellationToken)
                    : await _sync.SyncAsync(billing, subscriptionId, cancellationToken);
            if (result == "unknown-customer")
                _logger.LogError(LogEvents.CorrectByHand, "Subscription {SubscriptionId} names workspace {WorkspaceId}, which has no Stripe customer; ignored",
                    subscriptionId, workspaceId);
            if (result == "duplicate-subscription")
            {
                // Recorded first; the refund and the cancellation follow, and the worker retries them until done.
                if (!await _db.DuplicateSubscriptions.AnyAsync(d => d.SubscriptionId == subscriptionId, cancellationToken))
                {
                    _db.DuplicateSubscriptions.Add(DuplicateSubscription.Detect(subscriptionId, workspaceId, Now));
                    _logger.LogWarning(
                        "Workspace {WorkspaceId} got a second live subscription {Duplicate} while {Recorded} is live; refunding and cancelling it",
                        workspaceId, subscriptionId, billing.StripeSubscriptionId);
                }
                result = "duplicate-pending";
            }
            if (result == "applied" && billing.StripeSubscriptionId == subscriptionId && billing.CurrentPeriodEnd is { } periodEnd)
            {
                if (paidSession)
                    billing.MarkPaidThrough(periodEnd);
                if (paidInvoiceId is not null &&
                    (await _gateway.GetInvoiceAsync(paidInvoiceId, cancellationToken))?.PaidThrough(subscriptionId, billing.CurrentPeriodStart) is { } paid)
                    billing.MarkPaidThrough(paid);
            }
            if (completedSessionId is not null && billing.CheckoutSessionId == completedSessionId &&
                result is "applied" or "duplicate-pending" or DeletedWorkspaceSubscriptions.Unwanted)
                billing.ClearCheckout();
            _db.ProcessedStripeEvents.Add(ProcessedStripeEvent.Create(e.Id, e.Type, result, Now));
            await _db.SaveChangesAsync(cancellationToken);
            return result;
        }, cancellationToken);

        if (outcome == "applied")
            await _grants.RefreshAsync(workspaceId, cancellationToken);
        if (outcome == "duplicate-pending" && await _duplicates.ResolveAsync(subscriptionId, cancellationToken))
            outcome = "duplicate-cancelled";
        if (outcome == DeletedWorkspaceSubscriptions.Unwanted && await _duplicates.ResolveAsync(subscriptionId, cancellationToken))
            outcome = "deleted-workspace-cancelled";
        return outcome;
    }

    private Task<bool> IsDeletedAsync(string workspaceId, CancellationToken cancellationToken) =>
        _db.Workspaces.AsNoTracking().AnyAsync(w => w.Id == workspaceId && w.DeletedAt != null, cancellationToken);

    /// <summary>
    /// The workspace an event is for: the billing row that has the subscription or the customer (the stored mapping
    /// wins), else the event's metadata. Null for a workspace this control plane doesn't have.
    /// </summary>
    private async Task<string?> ResolveWorkspaceAsync(
        string? hint, string subscriptionId, string? customerId, CancellationToken cancellationToken)
    {
        var mapped = await _db.WorkspaceBillings.AsNoTracking()
            .Where(b => b.StripeSubscriptionId == subscriptionId || (customerId != null && b.StripeCustomerId == customerId))
            .Select(b => b.WorkspaceId)
            .FirstOrDefaultAsync(cancellationToken);
        if (mapped is not null)
            return mapped;
        if (hint is null)
            return null;
        var id = hint.Trim().ToLowerInvariant();
        return await _db.Workspaces.AsNoTracking().AnyAsync(w => w.Id == id, cancellationToken) ? id : null;
    }

    /// <summary>Adds a paid credit pack's credit once (the Checkout Session ID is the grant's unique source).</summary>
    private async Task<string> CreditAsync(
        StripeEventInfo e, StripeCheckoutSession session, string? workspaceId, CancellationToken cancellationToken)
    {
        if (session.PaymentStatus != "paid")
            return await RecordAsync(e, "not-paid", cancellationToken); // async_payment_succeeded follows
        if (!long.TryParse(session.Metadata.GetValueOrDefault("credit_micros"), out var micros) || micros <= 0 ||
            micros > 10_000 * Money.MicrosPerUsd)
        {
            _logger.LogError(LogEvents.CorrectByHand, "Checkout Session {SessionId} has no credit amount; no credit added", session.Id);
            return await RecordAsync(e, "invalid-metadata", cancellationToken);
        }
        var id = await CreditWorkspaceAsync(workspaceId, session.CustomerId, cancellationToken);
        if (id is null)
        {
            _logger.LogError(LogEvents.CorrectByHand, "Checkout Session {SessionId} is for no known workspace; no credit added", session.Id);
            return await RecordAsync(e, "unknown-workspace", cancellationToken);
        }
        if (await IsDeletedAsync(id, cancellationToken))
        {
            // Completed and async_payment_succeeded have different event IDs. A delayed second notification
            // must not refund a pack that the owner already received before deleting the workspace.
            if (await _db.CreditGrants.AnyAsync(g => g.SourceReference == session.Id, cancellationToken))
                return await RecordAsync(e, "already-credited", cancellationToken);
            return await RefundDeletedWorkspaceCreditAsync(e, session, id, cancellationToken);
        }

        return await _db.RetryOnConflictAsync(_ => _db.WithLockedLedgerAsync(id, _periods, async (ledger, _, _) =>
        {
            if (await IsProcessedAsync(e.Id, cancellationToken))
                return "duplicate";
            var outcome = "credit-added";
            if (await _db.CreditGrants.AnyAsync(g => g.SourceReference == session.Id, cancellationToken))
            {
                outcome = "already-credited";
            }
            else
            {
                ledger.AddCredit(micros);
                _db.CreditGrants.Add(CreditGrant.Create(id, micros,
                    $"credit pack {session.Metadata.GetValueOrDefault("credit_pack") ?? ""}".Trim(),
                    session.Metadata.GetValueOrDefault("account_id") is { } buyer && Ids.IsValid(buyer, Ids.Account) ? buyer : null,
                    Now, session.Id));
            }
            _db.ProcessedStripeEvents.Add(ProcessedStripeEvent.Create(e.Id, e.Type, outcome, Now));
            await _db.SaveChangesAsync(cancellationToken);
            return outcome;
        }, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// A credit pack paid after its workspace was deleted (the checkout was open at the deletion) is refunded in full
    /// instead of added. A failure to refund fails the event, so Stripe sends it again.
    /// </summary>
    private async Task<string> RefundDeletedWorkspaceCreditAsync(
        StripeEventInfo e, StripeCheckoutSession session, string workspaceId, CancellationToken cancellationToken)
    {
        try
        {
            if (session.PaymentIntentId is not { } payment || session.Id != e.ObjectId ||
                session.ClientReferenceId != workspaceId || session.Metadata.GetValueOrDefault("workspace_id") != workspaceId ||
                session.CustomerId == null || !await _db.WorkspaceBillings.AsNoTracking().AnyAsync(
                    b => b.WorkspaceId == workspaceId && b.StripeCustomerId == session.CustomerId, cancellationToken))
                throw new BillingProviderException("Could not verify the deleted workspace's Checkout payment.");
            await AutomaticRefund.EnsureAsync(_gateway, payment, session.AmountTotalCents, session.Currency,
                remaining => _gateway.RefundCheckoutPaymentAsync(session.Id, payment, remaining, cancellationToken), cancellationToken);
        }
        catch (BillingProviderException)
        {
            _logger.LogError(LogEvents.CorrectByHand,
                "Credit refund for deleted workspace {WorkspaceId}, session {SessionId}, event {EventId} is unconfirmed. " +
                "Reconcile in Stripe and redeliver the event if retries end", workspaceId, session.Id, e.Id);
            throw;
        }
        _logger.LogWarning("Credit pack {SessionId} was paid after workspace {WorkspaceId} was deleted; its payment was refunded",
            session.Id, workspaceId);
        return await RecordAsync(e, "refunded-deleted-workspace", cancellationToken);
    }

    /// <summary>The workspace a credit purchase is for: its customer's billing row, else the metadata hint.</summary>
    private async Task<string?> CreditWorkspaceAsync(string? hint, string? customerId, CancellationToken cancellationToken)
    {
        if (customerId is not null &&
            await _db.WorkspaceBillings.AsNoTracking().Where(b => b.StripeCustomerId == customerId).Select(b => b.WorkspaceId)
                .FirstOrDefaultAsync(cancellationToken) is { } mapped)
            return mapped;
        if (hint is null)
            return null;
        var id = hint.Trim().ToLowerInvariant();
        return await _db.Workspaces.AsNoTracking().AnyAsync(w => w.Id == id, cancellationToken) ? id : null;
    }

    // A refund is not a cancellation. Suppress only the verified current period, without modifying
    // Stripe, scheduled changes, other invoices or independent operator grants. The marker survives
    // a replay of invoice.paid, but cannot follow a new subscription or renewal.
    private async Task<string> SubscriptionRefundAsync(StripeEventInfo e, StripeCharge charge, StripeDispute? dispute, CancellationToken ct)
    {
        if (e.Type == "charge.dispute.created" || e.Type == "charge.dispute.closed" && dispute?.Status == "lost")
            return await SubscriptionDisputeAsync(e, charge, dispute?.Status == "lost", ct);
        if (e.Type is not ("charge.refunded" or "refund.updated") || charge.AmountRefundedCents != charge.AmountCents ||
            charge.VerifiedCustomerId is not { Length: > 0 } customer || charge.PaymentIntentId is not { Length: > 0 } intent ||
            charge.Metadata.ContainsKey("marketplace_order"))
            return await RecordAsync(e, "ignored", ct);

        var workspaceId = await _db.WorkspaceBillings.AsNoTracking().Where(b => b.StripeCustomerId == customer)
            .Select(b => b.WorkspaceId).SingleOrDefaultAsync(ct);
        if (workspaceId == null)
            return await RecordAsync(e, "ignored", ct);

        var result = await _db.WithLockedBillingAsync(workspaceId, async billing =>
        {
            if (await IsProcessedAsync(e.Id, ct)) return "duplicate";
            Task<string> Review()
            {
                _logger.LogError(LogEvents.CorrectByHand, "Refund of charge {ChargeId} needs reconciliation for workspace {WorkspaceId}; no grants changed",
                    charge.Id, workspaceId);
                return RecordAsync(e, "refund-review", ct);
            }
            if (billing.StripeCustomerId != customer || await IsDeletedAsync(workspaceId, ct)) return await Review();
            if (billing.PeriodRefunded()) return "already-refunded";
            if (!billing.HasLiveSubscription && billing.CheckoutSessionId != null)
                throw new BillingProviderException("Waiting for checkout reconciliation before applying the refund.");
            if (!billing.HasLiveSubscription || billing.StripeSubscriptionId is not { } id ||
                billing.RetainedUntil > Now) return await Review();
            var subscription = await _gateway.GetSubscriptionAsync(id, ct)
                ?? throw new BillingProviderException("Could not verify the refunded subscription.");
            if (subscription.Id != id || subscription.CustomerId != customer ||
                subscription.Metadata.GetValueOrDefault("workspace_id") != workspaceId ||
                subscription.Metadata.ContainsKey("marketplace_order") || subscription.LatestInvoiceId is not { } invoiceId ||
                subscription.Status is not ("active" or "past_due" or "unpaid")) return await Review();
            var invoice = await _gateway.GetInvoiceAsync(invoiceId, ct)
                ?? throw new BillingProviderException("Could not verify the refunded invoice.");
            if (invoice.Id != invoiceId || invoice.SubscriptionId != id || invoice.Status != "paid" ||
                invoice.BillingReason is not ("subscription_create" or "subscription_cycle") ||
                invoice.FullPayment is not { } paid || paid.PaymentIntentId != intent || paid.CustomerId != customer ||
                paid.AmountCents != charge.AmountCents || paid.Currency != charge.Currency ||
                !ExactPeriod(subscription, paid)) return await Review();
            var mapped = _sync.Map(subscription);
            if (mapped.CurrentPeriodStart != billing.CurrentPeriodStart || mapped.CurrentPeriodEnd != billing.CurrentPeriodEnd ||
                !PlanChanges.Same(mapped.Items, billing.Items))
                throw new BillingProviderException("Waiting for subscription reconciliation before applying the refund.");

            var refunds = await _gateway.ListRefundsAsync(intent, ct);
            var succeeded = refunds.Where(r => r.Status == "succeeded").ToArray();
            if (refunds.Any(r => r.Status is "pending" or "requires_action"))
                throw new BillingProviderException("The subscription refund is not yet final.");
            if (succeeded.Any(r => r.AmountCents <= 0 || r.Currency != charge.Currency || r.ChargeId != charge.Id ||
                    r.DuplicateSubscriptionId != null) ||
                succeeded.Select(r => r.Id).Distinct().Count() != succeeded.Length ||
                succeeded.Sum(r => (decimal)r.AmountCents) != charge.AmountCents) return await Review();
            billing.RefundCurrentPeriod();
            await _db.SaveChangesAsync(ct);
            return "period-refunded";
        }, ct);
        if (result is not ("period-refunded" or "already-refunded")) return result;
        // Ledger work takes a separate lock. A crash after the billing commit must leave this
        // notification retryable. Repeating the ledger refresh is safe, even after a renewal.
        await _grants.RefreshAsync(workspaceId, ct);
        return await RecordAsync(e, result, ct);
    }

    /// <summary>
    /// A chargeback may still be won, so the plan stays until a person has looked: when it comes, and when it is lost. A
    /// dispute of anything else than a workspace's payment isn't ours.
    /// </summary>
    private async Task<string> SubscriptionDisputeAsync(StripeEventInfo e, StripeCharge charge, bool lost, CancellationToken ct)
    {
        if (charge.CustomerId is not { } customer || charge.Metadata.ContainsKey("marketplace_order") ||
            await _db.WorkspaceBillings.AsNoTracking().Where(b => b.StripeCustomerId == customer)
                .Select(b => b.WorkspaceId).SingleOrDefaultAsync(ct) is not { } workspaceId)
            return await RecordAsync(e, "ignored", ct);
        _logger.LogError(LogEvents.CorrectByHand, "{Dispute} dispute of charge {ChargeId} needs a decision for workspace {WorkspaceId}; its plan stays",
            lost ? "The lost" : "A new", charge.Id, workspaceId);
        return await RecordAsync(e, lost ? "dispute-lost" : "dispute-review", ct);
    }

    /// <summary>
    /// The invoice pays for exactly the plan's items in the current period. On-demand usage doesn't count: its metered
    /// item is billed in arrears, on the same invoice as the next period.
    /// </summary>
    private bool ExactPeriod(StripeSubscription subscription, PaidSubscriptionInvoice paid)
    {
        var items = subscription.Items.Where(i => !i.Price.Metered).ToList();
        var metered = subscription.Items.Where(i => i.Price.Metered).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var plan = paid.Lines.Where(l => !metered.Contains(l.ItemId)).ToList();
        if (items.Count == 0 || plan.Count != items.Count ||
            plan.Select(l => (l.Start, l.End)).Distinct().Count() != 1 ||
            plan.Select(l => l.ItemId).Distinct().Count() != plan.Count) return false;
        var lines = plan.ToDictionary(l => l.ItemId);
        return items.All(item => lines.Remove(item.Id, out var line) &&
            item.Price.Currency == paid.Currency && item.Price.Id == line.PriceId && item.Quantity == line.Quantity &&
            item.CurrentPeriodStart == line.Start && item.CurrentPeriodEnd == line.End &&
            line.Start <= Now && Now < line.End);
    }

    /// <summary>
    /// A refunded or disputed credit-pack payment takes back the credit it added, in proportion to the amount refunded
    /// or disputed (once per amount: <c>reversal:{charge}:...</c> grants). The balance may go negative, which blocks new
    /// reservations until more credit or the next period's included usage covers it. A dispute the merchant won, an
    /// inquiry closed without a chargeback and a refund that failed take nothing: what they took is given back (a
    /// positive <c>reversal:</c> grant), down to what the other refunds and disputes still take. Every event reads the
    /// charge anew, so any of them corrects what an earlier one missed.
    /// </summary>
    private async Task<string> ReversalAsync(StripeEventInfo e, string? chargeId, string? disputeId, CancellationToken cancellationToken)
    {
        StripeDispute? dispute = null;
        if (disputeId is not null)
        {
            dispute = await _gateway.GetDisputeAsync(disputeId, cancellationToken);
            if (dispute is null)
                return await RecordAsync(e, "dispute-not-found", cancellationToken);
            chargeId = dispute.ChargeId;
        }
        var charge = chargeId is null ? null : await _gateway.GetChargeAsync(chargeId, cancellationToken);
        if (charge is null || charge.Id != chargeId || charge.AmountCents <= 0)
            return await RecordAsync(e, "charge-not-found", cancellationToken);
        if (!long.TryParse(charge.Metadata.GetValueOrDefault("credit_micros"), out var credited) || credited <= 0)
            return await SubscriptionRefundAsync(e, charge, dispute, cancellationToken);
        var workspaceId = await CreditWorkspaceAsync(charge.Metadata.GetValueOrDefault("workspace_id"), null, cancellationToken);
        if (workspaceId is null)
            return await RecordAsync(e, "unknown-workspace", cancellationToken);
        if (await IsDeletedAsync(workspaceId, cancellationToken))
        {
            if (e.Type == "refund.failed")
            {
                // This can arrive after the original Checkout event has exhausted its delivery attempts.
                _logger.LogError(LogEvents.CorrectByHand,
                    "Failed credit refund for deleted workspace {WorkspaceId}, charge {ChargeId}. Reconcile the original payment in Stripe",
                    workspaceId, charge.Id);
                return await RecordAsync(e, "refund-review", cancellationToken);
            }
            return await RecordAsync(e, "deleted-workspace", cancellationToken);
        }

        var prefix = $"reversal:{charge.Id}:";
        IQueryable<CreditGrant> Reversals() => _db.CreditGrants
            .Where(g => g.WorkspaceId == workspaceId && g.SourceReference != null && g.SourceReference.StartsWith(prefix));
        // What was taken before Stripe is read. If another event changes it meanwhile, this read may be the older one.
        var seenReversals = await Reversals().CountAsync(cancellationToken);
        charge = await _gateway.GetChargeAsync(charge.Id, cancellationToken) is { } fresh && fresh.Id == charge.Id
            ? fresh
            : throw new BillingProviderException("The charge can't be read. Retry the credit adjustment.");
        var refunded = await RefundedCentsAsync(charge, cancellationToken);

        // Read every page before taking the ledger lock. A late event for a won dispute must
        // never restore credit that another open or lost dispute on this charge still covers.
        var disputes = await _gateway.ListDisputesAsync(charge.Id, cancellationToken);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long disputed = 0;
        foreach (var item in disputes)
        {
            if (item.ChargeId != charge.Id || item.AmountCents < 0 || !seen.Add(item.Id))
                throw new BillingProviderException("Inconsistent dispute list. Retry the credit adjustment.");
            if (item.Status is "won" or "warning_closed" or "prevented")
                continue;
            disputed += Math.Min(item.AmountCents, charge.AmountCents - disputed);
        }
        if (disputeId is not null && !seen.Contains(disputeId))
            throw new BillingProviderException("The dispute is missing from its charge. Retry the credit adjustment.");

        // A refund may overlap with any of the disputes. Reverse only the larger aggregate.
        var reversedCents = Math.Min(charge.AmountCents, Math.Max(refunded, disputed));
        // The most extra a review could identify is the smaller aggregate or the remaining
        // charge, whichever is less. Avoid adding the two totals before capping them.
        var reviewCents = Math.Min(Math.Min(refunded, disputed), charge.AmountCents - reversedCents);
        var target = (long)((decimal)credited * reversedCents / charge.AmountCents);
        var result = await _db.RetryOnConflictAsync(_ => _db.WithLockedLedgerAsync(workspaceId, _periods, async (ledger, _, _) =>
        {
            if (await IsProcessedAsync(e.Id, cancellationToken))
                return "duplicate";
            if (await Reversals().CountAsync(cancellationToken) != seenReversals)
                throw new BillingProviderException("Another event adjusted this charge's credit meanwhile. Retry the credit adjustment.");
            var already = -await Reversals().SumAsync(g => g.AmountMicros, cancellationToken);
            var deduct = target - already;
            var outcome = "nothing-to-reverse";
            if (deduct > 0)
            {
                ledger.DeductCredit(deduct);
                _db.CreditGrants.Add(CreditGrant.Create(workspaceId, -deduct,
                    disputeId is null ? "credit pack refunded" : "credit pack disputed", null, Now, prefix + e.Id));
                outcome = "credit-reversed";
                _logger.LogWarning("Workspace {WorkspaceId}: {Amount} USD of credit taken back ({Type} of charge {Charge})",
                    workspaceId, Money.FormatUsd(deduct), e.Type, charge.Id);
            }
            else if (deduct < 0 && (disputeId is not null || e.Type is "refund.updated" or "refund.failed"))
            {
                // The dispute was won (or the inquiry closed), or the refund failed: the payment stands, so its credit is back.
                ledger.AddCredit(-deduct);
                _db.CreditGrants.Add(CreditGrant.Create(workspaceId, -deduct,
                    disputeId is null ? "credit pack refund failed" : "credit pack dispute won", null, Now, prefix + e.Id));
                outcome = "credit-restored";
                _logger.LogInformation("Workspace {WorkspaceId}: {Amount} USD of credit given back ({Type} of charge {Charge})",
                    workspaceId, Money.FormatUsd(-deduct), e.Type, charge.Id);
            }
            var processed = ProcessedStripeEvent.Create(e.Id, e.Type, outcome, Now);
            if (refunded > 0 && disputed > 0 && !IsRoutine(e, outcome))
                processed.RequireCreditReview(charge.Id, reviewCents);
            _db.ProcessedStripeEvents.Add(processed);
            await _db.SaveChangesAsync(cancellationToken);
            return outcome;
        }, cancellationToken), cancellationToken);

        if (result != "duplicate" && reviewCents > 0 && !IsRoutine(e, result))
            _logger.LogError(LogEvents.CorrectByHand, "Check partial refund and dispute overlap for charge {Charge} (event {EventId}): " +
                "refunded {RefundedCents} cents, disputed {DisputedCents} cents, reversal target {ReversedCents} cents, " +
                "review up to {ReviewCents} additional cents",
                charge.Id, e.Id, refunded, disputed, reversedCents, reviewCents);
        return result;
    }

    /// <summary>Stripe also reports each piece of evidence. One that changes nothing asks nobody to look again.</summary>
    private static bool IsRoutine(StripeEventInfo e, string outcome) =>
        outcome == "nothing-to-reverse" && e.Type is "charge.dispute.updated" or "charge.dispute.funds_reinstated";

    /// <summary>What the charge's refunds took back or still will: failed and cancelled ones return the money to us.</summary>
    private async Task<long> RefundedCentsAsync(StripeCharge charge, CancellationToken cancellationToken)
    {
        if (charge.AmountRefundedCents == 0 || charge.PaymentIntentId is not { } payment)
            return charge.AmountRefundedCents;
        var refunds = await _gateway.ListRefundsAsync(payment, cancellationToken);
        return Math.Min(charge.AmountRefundedCents,
            refunds.Where(r => r.Counts && (r.ChargeId is null || r.ChargeId == charge.Id)).Sum(r => r.AmountCents));
    }
}
