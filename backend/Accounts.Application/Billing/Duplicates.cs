using Accounts.Application.Abstractions;
using Accounts.Domain.Billing;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Accounts.Application.Billing;

/// <summary>
/// Gets rid of an unwanted subscription recorded by the webhook (<see cref="DuplicateSubscription"/>: a second live
/// one, or one that started after its workspace was deleted): first refunds its latest payment, then cancels it.
/// Each step is recorded when done; a failure is retried with backoff by the billing worker
/// (<see cref="ResolveDuplicateSubscriptionsCommand"/>) until both are done. Stripe's idempotency keys last only 24
/// hours, so before refunding a payment the resolver looks for a refund it already made (a request whose answer was
/// lost) and counts that as done.
/// </summary>
public sealed class DuplicateResolver
{
    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly TimeProvider _time;
    private readonly ILogger<DuplicateResolver> _logger;

    public DuplicateResolver(IAccountsDbContext db, IBillingGateway gateway, TimeProvider time, ILogger<DuplicateResolver> logger)
    {
        _db = db;
        _gateway = gateway;
        _time = time;
        _logger = logger;
    }

    /// <returns>True when the duplicate is refunded and cancelled.</returns>
    public async Task<bool> ResolveAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        var duplicate = await _db.DuplicateSubscriptions.FirstOrDefaultAsync(d => d.SubscriptionId == subscriptionId, cancellationToken);
        if (duplicate is null)
            return false;
        if (duplicate.IsResolved)
            return true;
        try
        {
            if (duplicate.RefundedAt is null)
            {
                var refunded = await RefundAsync(subscriptionId, duplicate.Reason, cancellationToken);
                duplicate.MarkRefunded(refunded, _time.GetUtcNow().UtcDateTime);
                await _db.SaveChangesAsync(cancellationToken);
            }
            await _gateway.CancelSubscriptionNowAsync(subscriptionId, cancellationToken);
            duplicate.MarkCanceled(_time.GetUtcNow().UtcDateTime);
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogWarning(
                "{Reason} subscription {SubscriptionId} of workspace {WorkspaceId} was cancelled{Refund}",
                Describe(duplicate.Reason), subscriptionId, duplicate.WorkspaceId,
                duplicate.Refunded ? " and its payment refunded" : " (no payment to refund)");
            return true;
        }
        catch (BillingProviderException ex)
        {
            duplicate.RecordFailure(ex.Message, _time.GetUtcNow().UtcDateTime + BillingRetry.Backoff(duplicate.Attempts + 1));
            await _db.SaveChangesAsync(cancellationToken);
            var (level, number) = BillingRetry.Severity(duplicate.Attempts);
            _logger.Log(level, number,
                "{Reason} subscription {SubscriptionId} of workspace {WorkspaceId} isn't refunded and cancelled yet " +
                "(attempt {Attempt}): {Error}", Describe(duplicate.Reason), subscriptionId, duplicate.WorkspaceId,
                duplicate.Attempts, ex.Message);
            return false;
        }
    }

    private static string Describe(UnwantedSubscriptionReason reason) =>
        reason == UnwantedSubscriptionReason.DeletedWorkspace ? "Deleted workspace's" : "Duplicate";

    /// <returns>Whether there was a payment to refund.</returns>
    private async Task<bool> RefundAsync(string subscriptionId, UnwantedSubscriptionReason reason, CancellationToken cancellationToken)
    {
        // Stripe's refund reasons: a second subscription is a duplicate charge; one for a deleted workspace is the
        // customer's own doing (they deleted it while a checkout was open).
        var stripeReason = reason == UnwantedSubscriptionReason.DeletedWorkspace ? "requested_by_customer" : "duplicate";
        var payments = await _gateway.GetLatestInvoicePaymentsAsync(subscriptionId, cancellationToken);
        foreach (var payment in payments)
        {
            var refunds = (await _gateway.ListRefundsAsync(payment.PaymentIntentId, cancellationToken)).Where(r => r.Counts).ToList();
            if (refunds.Any(r => r.DuplicateSubscriptionId == subscriptionId) || refunds.Sum(r => r.AmountCents) >= payment.AmountCents)
                continue; // refunded already: by an earlier attempt whose answer was lost, or by hand
            await _gateway.RefundSubscriptionPaymentAsync(subscriptionId, payment.PaymentIntentId, stripeReason, cancellationToken);
        }
        return payments.Count > 0;
    }
}

/// <summary>Retries the refund and cancellation of unwanted subscriptions that are due.</summary>
/// <returns>How many were resolved.</returns>
public sealed record ResolveDuplicateSubscriptionsCommand(int BatchSize = 20) : IRequest<int>;

public sealed class ResolveDuplicateSubscriptionsCommandHandler : IRequestHandler<ResolveDuplicateSubscriptionsCommand, int>
{
    private readonly IAccountsDbContext _db;
    private readonly DuplicateResolver _resolver;
    private readonly TimeProvider _time;

    public ResolveDuplicateSubscriptionsCommandHandler(IAccountsDbContext db, DuplicateResolver resolver, TimeProvider time)
    {
        _db = db;
        _resolver = resolver;
        _time = time;
    }

    public async Task<int> Handle(ResolveDuplicateSubscriptionsCommand request, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var due = await _db.DuplicateSubscriptions.AsNoTracking()
            .Where(d => (d.RefundedAt == null || d.CanceledAt == null) && d.NextAttemptAt <= now)
            .OrderBy(d => d.NextAttemptAt)
            .Select(d => d.SubscriptionId)
            .Take(request.BatchSize)
            .ToListAsync(cancellationToken);
        var resolved = 0;
        foreach (var id in due)
        {
            if (await _resolver.ResolveAsync(id, cancellationToken))
                resolved++;
            _db.ClearChanges();
        }
        return resolved;
    }
}
