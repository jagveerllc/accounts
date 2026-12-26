using System.Linq.Expressions;
using Accounts.Application.Abstractions;
using Accounts.Application.Billing;
using Accounts.Application.Commerce;
using Accounts.Domain.ClaimSync;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Common;

/// <summary>
/// The work one outbox still has to do, for <c>GET /metrics</c>: how many items are pending, since when the oldest has
/// waited, how many of them failed at least once (retrying with backoff) and, where the worker can give up, how many
/// it gave up on (kept as records).
/// </summary>
/// <param name="Outbox">A stable name (<see cref="Outboxes"/>), the metrics' <c>outbox</c> label.</param>
/// <param name="OldestPendingSince">When the oldest pending item became due; null when nothing is pending.</param>
/// <param name="Retrying">Pending items that failed at least once; null where items aren't retried one by one.</param>
/// <param name="GivenUp">Items the worker gave up on; null where it never gives up.</param>
/// <param name="Mismatched">
/// On-demand reconciliation only: periods reconciled in the last <see cref="GetOutboxBacklogQueryHandler.MismatchWindow"/>
/// whose Stripe meter total differs from what the ledger reported (over- or under-billing).
/// </param>
public sealed record OutboxBacklog(
    string Outbox, int Pending, DateTime? OldestPendingSince, int? Retrying, int? GivenUp, int? Mismatched = null);

/// <summary>The outboxes' names in the metrics.</summary>
public static class Outboxes
{
    /// <summary><c>ClaimSyncRequests</c>: claims to write to the identity provider.</summary>
    public const string ClaimSync = "claim_sync";

    /// <summary><c>AccountDeletions</c> whose identity provider user isn't deleted yet.</summary>
    public const string IdentityDeletion = "identity_deletion";

    /// <summary><c>IdentityProvisioningRetries</c>: users from the identity provider's events without an account yet.</summary>
    public const string IdentityProvisioning = "identity_provisioning";

    /// <summary><c>MeterEventReports</c> not accepted by Stripe yet.</summary>
    public const string MeterEventReports = "meter_event_reports";

    /// <summary><c>OnDemandPeriods</c> that ended at least <c>Billing:ReconcileDelay</c> ago and aren't reconciled.</summary>
    public const string OnDemandReconciliation = "on_demand_reconciliation";

    /// <summary><c>DuplicateSubscriptions</c> not both refunded and cancelled yet.</summary>
    public const string DuplicateSubscriptions = "duplicate_subscriptions";

    /// <summary><c>UsageAlerts</c> neither sent nor dropped.</summary>
    public const string UsageAlerts = "usage_alerts";

    /// <summary><c>BillingCustomerUpdates</c>: Stripe customers' names and emails to bring in line with the workspace.</summary>
    public const string BillingCustomerUpdates = "billing_customer_updates";

    /// <summary><c>NotificationEmails</c> (membership and account emails) neither sent nor dropped.</summary>
    public const string NotificationEmails = "notification_emails";

    /// <summary>The marketplace's Stripe events not booked yet; given up after 20 attempts, for an operator to retry.</summary>
    public const string MarketplaceEvents = "marketplace_events";

    /// <summary>Creators' transfers and reversals Stripe hasn't confirmed; given up after 20 hours, for an operator to look up.</summary>
    public const string MarketplaceTransfers = "marketplace_transfers";

    /// <summary>Marketplace payments held until an operator releases or refunds them.</summary>
    public const string MarketplaceReviews = "marketplace_reviews";
}

/// <summary>Every outbox's backlog, read from the database (a few indexed counts per outbox).</summary>
public sealed record GetOutboxBacklogQuery : IRequest<IReadOnlyList<OutboxBacklog>>;

public sealed class GetOutboxBacklogQueryHandler : IRequestHandler<GetOutboxBacklogQuery, IReadOnlyList<OutboxBacklog>>
{
    /// <summary>How long a reconciled period with a mismatch counts in <see cref="OutboxBacklog.Mismatched"/>.</summary>
    public static readonly TimeSpan MismatchWindow = TimeSpan.FromDays(31);

    private readonly IAccountsDbContext _db;
    private readonly BillingOptions _billing;
    private readonly TimeProvider _time;
    private readonly IMarketplaceRecords _marketplace;

    public GetOutboxBacklogQueryHandler(
        IAccountsDbContext db, IOptions<BillingOptions> billing, TimeProvider time, IMarketplaceRecords marketplace)
    {
        _marketplace = marketplace;
        _db = db;
        _billing = billing.Value;
        _time = time;
    }

    public async Task<IReadOnlyList<OutboxBacklog>> Handle(GetOutboxBacklogQuery request, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var reconcileCutoff = now - _billing.ReconcileDelay;
        var maxAttempts = IdentityProvisioningRetry.MaxAttempts;

        return
        [
            await ReadAsync(Outboxes.ClaimSync, _db.ClaimSyncRequests, r => true, r => r.EnqueuedAt, r => r.Attempts > 0,
                cancellationToken: cancellationToken),
            await ReadAsync(Outboxes.IdentityDeletion, _db.AccountDeletions, d => d.IdentityDeletedAt == null, d => d.DeletedAt,
                d => d.IdentityAttempts > 0, cancellationToken: cancellationToken),
            await ReadAsync(Outboxes.IdentityProvisioning, _db.IdentityProvisioningRetries, r => r.Attempts < maxAttempts,
                r => r.FirstFailedAt, r => r.Attempts > 0, r => r.Attempts >= maxAttempts, cancellationToken),
            await ReadAsync(Outboxes.MeterEventReports, _db.MeterEventReports, r => r.ReportedAt == null && r.AbandonedAt == null,
                r => r.CreatedAt, r => r.Attempts > 0, r => r.AbandonedAt != null, cancellationToken),
            await ReconciliationAsync(reconcileCutoff, now - MismatchWindow, cancellationToken),
            await ReadAsync(Outboxes.DuplicateSubscriptions, _db.DuplicateSubscriptions, d => d.RefundedAt == null || d.CanceledAt == null,
                d => d.DetectedAt, d => d.Attempts > 0, cancellationToken: cancellationToken),
            await ReadAsync(Outboxes.UsageAlerts, _db.UsageAlerts, a => a.SentAt == null && a.DroppedAt == null, a => a.CreatedAt,
                a => a.Attempts > 0, cancellationToken: cancellationToken),
            await ReadAsync(Outboxes.BillingCustomerUpdates, _db.BillingCustomerUpdates, u => true, u => u.EnqueuedAt,
                u => u.Attempts > 0, cancellationToken: cancellationToken),
            await ReadAsync(Outboxes.NotificationEmails, _db.NotificationEmails, e => e.SentAt == null && e.DroppedAt == null,
                e => e.CreatedAt, e => e.Attempts > 0, cancellationToken: cancellationToken),
            .. await _marketplace.BacklogAsync(cancellationToken)
        ];
    }

    private static async Task<OutboxBacklog> ReadAsync<T>(
        string outbox, IQueryable<T> rows, Expression<Func<T, bool>> pending, Expression<Func<T, DateTime>> since,
        Expression<Func<T, bool>> retrying, Expression<Func<T, bool>>? givenUp = null,
        CancellationToken cancellationToken = default) where T : class
    {
        var source = rows.AsNoTracking();
        var waiting = source.Where(pending);
        var count = await waiting.CountAsync(cancellationToken);
        DateTime? oldest = count == 0 ? null : await waiting.Select(since).OrderBy(t => t).FirstAsync(cancellationToken);
        var failing = count == 0 ? 0 : await waiting.Where(retrying).CountAsync(cancellationToken);
        int? abandoned = givenUp is null ? null : await source.Where(givenUp).CountAsync(cancellationToken);
        return new OutboxBacklog(outbox, count, oldest is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null, failing, abandoned);
    }

    /// <summary>
    /// Ended periods with reported on-demand usage that are due for reconciliation (their end plus
    /// <c>Billing:ReconcileDelay</c> has passed) and aren't reconciled: waiting for meter reports still pending, for a
    /// Stripe customer, or for Stripe's meter to answer.
    /// </summary>
    private async Task<OutboxBacklog> ReconciliationAsync(DateTime cutoff, DateTime mismatchesSince, CancellationToken cancellationToken)
    {
        var periods = _db.OnDemandPeriods.AsNoTracking();
        var due = periods.Where(p => p.ReconciledAt == null && p.QueuedCents > 0 && p.PeriodEnd <= cutoff);
        var count = await due.CountAsync(cancellationToken);
        DateTime? oldestEnd = count == 0 ? null : await due.Select(p => p.PeriodEnd).OrderBy(t => t).FirstAsync(cancellationToken);
        var mismatched = await periods
            .CountAsync(p => p.ReconciledAt >= mismatchesSince && p.MeterCents != p.QueuedCents, cancellationToken);
        return new OutboxBacklog(
            Outboxes.OnDemandReconciliation, count,
            oldestEnd is { } end ? DateTime.SpecifyKind(end + _billing.ReconcileDelay, DateTimeKind.Utc) : null,
            Retrying: null, GivenUp: null, mismatched);
    }
}
