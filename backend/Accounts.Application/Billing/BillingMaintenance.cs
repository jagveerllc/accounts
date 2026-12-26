using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Common;
using Accounts.Domain.Billing;
using Accounts.Domain.Workspaces;
using Jagveer.Platform.Runtime.Hosting;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Globalization;

namespace Accounts.Application.Billing;

/// <summary>
/// Applies pending decreases at the period boundary (saas-design.md 12.5). Each change takes effect at the period end recorded
/// when it was requested (<see cref="WorkspaceBilling.PendingEffectiveAt"/>). Shortly before that
/// (<c>Billing:PendingChangeLead</c>) it goes to Stripe without proration, so the renewal invoice has the lower
/// values, and the old items stay as entitlements (and their period as the usage period) until the period ends. If
/// that moment has passed (the worker was down, or Stripe's renewal arrived first), it is applied at once with
/// prorations, which credit the difference for the new period.
/// </summary>
/// <returns>How many workspaces were changed.</returns>
public sealed record ApplyPendingChangesCommand(int BatchSize = 20) : IRequest<int>;

public sealed class ApplyPendingChangesCommandHandler : IRequestHandler<ApplyPendingChangesCommand, int>
{
    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly PriceBook _prices;
    private readonly ProductCatalog _catalog;
    private readonly SubscriptionSync _sync;
    private readonly LedgerGrants _grants;
    private readonly BillingOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ApplyPendingChangesCommandHandler> _logger;

    public ApplyPendingChangesCommandHandler(
        IAccountsDbContext db, IBillingGateway gateway, PriceBook prices, ProductCatalog catalog, SubscriptionSync sync,
        LedgerGrants grants, IOptions<BillingOptions> options, TimeProvider time, ILogger<ApplyPendingChangesCommandHandler> logger)
    {
        _db = db;
        _gateway = gateway;
        _prices = prices;
        _catalog = catalog;
        _sync = sync;
        _grants = grants;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<int> Handle(ApplyPendingChangesCommand request, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var threshold = now + _options.PendingChangeLead;
        var due = await _db.WorkspaceBillings.AsNoTracking()
            .Where(b => b.PendingItems != null && b.StripeSubscriptionId != null && !b.CancelAtPeriodEnd &&
                        b.PendingEffectiveAt != null && b.PendingEffectiveAt <= threshold)
            .OrderBy(b => b.PendingEffectiveAt)
            .Select(b => b.WorkspaceId)
            .Take(request.BatchSize)
            .ToListAsync(cancellationToken);
        if (due.Count > 0)
            await _prices.EnsureLoadedAsync(_gateway, cancellationToken);

        var applied = 0;
        foreach (var workspaceId in due)
        {
            try
            {
                await RetainAsync(workspaceId, cancellationToken);
                if (await ApplyAsync(workspaceId, cancellationToken))
                {
                    applied++;
                    await _grants.RefreshAsync(workspaceId, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not apply the pending plan change of workspace {WorkspaceId}; retrying next round", workspaceId);
            }
            _db.ClearChanges();
        }
        return applied;
    }

    /// <summary>
    /// Keeps the paid items as entitlements until the period ends, committed before Stripe hears of the change: once
    /// Stripe has it, a webhook may record the lower items at any moment, also when this process can't save.
    /// </summary>
    private Task<bool> RetainAsync(string workspaceId, CancellationToken cancellationToken) =>
        _db.WithLockedBillingAsync(workspaceId, async billing =>
        {
            var now = _time.GetUtcNow().UtcDateTime;
            if (billing is not { PendingItems: not null, PendingEffectiveAt: { } effectiveAt, CurrentPeriodStart: { } start } ||
                !billing.HasLiveSubscription || billing.CancelAtPeriodEnd || billing.CurrentPeriodEnd != effectiveAt ||
                now >= effectiveAt || effectiveAt - _options.PendingChangeLead > now || billing.RetainsUntil(effectiveAt))
                return false;
            billing.Retain(billing.Items, start, effectiveAt, now, _options.PastDueGracePeriod);
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);

    private Task<bool> ApplyAsync(string workspaceId, CancellationToken cancellationToken) =>
        _db.WithLockedBillingAsync(workspaceId, async billing =>
        {
            if (billing is not { PendingItems: not null, PendingEffectiveAt: { } effectiveAt, StripeSubscriptionId: { } subscriptionId } ||
                !billing.HasLiveSubscription)
                return false;
            var subscription = await _gateway.GetSubscriptionAsync(subscriptionId, cancellationToken);
            if (subscription is null)
                return false;
            _sync.Apply(billing, subscription);
            var now = _time.GetUtcNow().UtcDateTime;
            if (billing.PendingItems is not { } pending || billing.CancelAtPeriodEnd || billing.CurrentPeriodEnd is not { } end)
            {
                await _db.SaveChangesAsync(cancellationToken);
                return false;
            }
            if (effectiveAt - _options.PendingChangeLead > now)
            {
                await _db.SaveChangesAsync(cancellationToken);
                return false;
            }

            // Before the boundary while Stripe is still in the period the change was meant to end; otherwise catch up.
            var beforeBoundary = now < effectiveAt && end == effectiveAt;
            // Members may have joined since the decrease was requested; never go below the billable members.
            var billable = await BillableSeats.CountAsync(_db, workspaceId, cancellationToken);
            var target = pending
                .Select(i => _catalog.Billing.FindItem(i.Item) is { PerSeat: true } && i.Quantity < billable ? i with { Quantity = billable } : i)
                .ToList();
            if (_catalog.Billing.AnyClosed(target))
                throw new BillingProviderException("A pending plan includes an item closed to renewals.");
            var changes = PlanChanges.Diff(_sync.CurrentItems(subscription), target, _catalog, _prices, _sync.OnDemandItem(subscription));
            if (changes.Count > 0)
            {
                subscription = await _gateway.UpdateSubscriptionAsync(subscriptionId,
                    new SubscriptionUpdate(changes, beforeBoundary ? "none" : "create_prorations")
                        .WithKey($"pending-{workspaceId}-{billing.PendingRequestedAt?.Ticks}", subscription),
                    cancellationToken);
                _sync.Apply(billing, subscription);
            }
            // An interval change moves Stripe's anchor and charges the new period at once: once that invoice is paid,
            // the period is (invoice.paid also says so, if it comes later).
            if (billing.AwaitingPeriodPayment && subscription.LatestInvoiceId is { } latest &&
                (await _gateway.GetInvoiceAsync(latest, cancellationToken))?.PaidThrough(subscriptionId, billing.CurrentPeriodStart) is { } paid)
                billing.MarkPaidThrough(paid);
            billing.ClearPending();
            await _db.EnqueueWorkspaceClaimSyncAsync(workspaceId, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
            if (beforeBoundary)
                _logger.LogInformation("Applied the pending plan change of workspace {WorkspaceId} before renewal, without proration", workspaceId);
            else
                _logger.LogWarning(
                    "Applied the pending plan change of workspace {WorkspaceId} after its effective time {EffectiveAt:u}, with prorations",
                    workspaceId, effectiveAt);
            return true;
        }, cancellationToken);
}

internal static class BillableSeats
{
    /// <summary>What takes a seat: billable people and Member agents (<see cref="Workspace.BillableMemberCount"/>).</summary>
    public static async Task<int> CountAsync(IAccountsDbContext db, string workspaceId, CancellationToken cancellationToken) =>
        await db.Members.AsNoTracking().CountAsync(m => m.WorkspaceId == workspaceId && m.Role != WorkspaceRole.Viewer, cancellationToken) +
        await db.Agents.AsNoTracking().CountAsync(a => a.WorkspaceId == workspaceId && a.Role != WorkspaceRole.Viewer, cancellationToken);
}

/// <summary>
/// Billable members must never exceed the seats Stripe bills. If they do at renewal (from any path), the quantity is
/// raised and logged: just before the renewal without proration (the renewal invoice charges it), or just after it
/// (within a day of the period start) with an immediate prorated invoice.
/// </summary>
/// <returns>How many subscriptions were raised.</returns>
public sealed record EnforcePaidSeatsCommand(int BatchSize = 50) : IRequest<int>;

public sealed class EnforcePaidSeatsCommandHandler : IRequestHandler<EnforcePaidSeatsCommand, int>
{
    public static readonly TimeSpan AfterRenewalWindow = TimeSpan.FromDays(1);

    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly PriceBook _prices;
    private readonly ProductCatalog _catalog;
    private readonly SubscriptionSync _sync;
    private readonly LedgerGrants _grants;
    private readonly BillingOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<EnforcePaidSeatsCommandHandler> _logger;

    public EnforcePaidSeatsCommandHandler(
        IAccountsDbContext db, IBillingGateway gateway, PriceBook prices, ProductCatalog catalog, SubscriptionSync sync,
        LedgerGrants grants, IOptions<BillingOptions> options, TimeProvider time, ILogger<EnforcePaidSeatsCommandHandler> logger)
    {
        _db = db;
        _gateway = gateway;
        _prices = prices;
        _catalog = catalog;
        _sync = sync;
        _grants = grants;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<int> Handle(EnforcePaidSeatsCommand request, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var soon = now + _options.PendingChangeLead;
        var recently = now - AfterRenewalWindow;
        var raised = 0;
        string? after = null;
        // Every due subscription, a page at a time in a stable order.
        for (;;)
        {
            var page = await _db.WorkspaceBillings.AsNoTracking()
                .Where(b => b.StripeSubscriptionId != null && !b.CancelAtPeriodEnd &&
                            (b.Status == SubscriptionStatus.Active || b.Status == SubscriptionStatus.Trialing || b.Status == SubscriptionStatus.PastDue) &&
                            (b.CurrentPeriodEnd <= soon || b.CurrentPeriodStart >= recently) &&
                            (after == null || string.Compare(b.WorkspaceId, after) > 0))
                .OrderBy(b => b.WorkspaceId)
                .Select(b => new
                {
                    b.WorkspaceId,
                    b.Items,
                    Billable = _db.Members.Count(m => m.WorkspaceId == b.WorkspaceId && m.Role != WorkspaceRole.Viewer) +
                               _db.Agents.Count(a => a.WorkspaceId == b.WorkspaceId && a.Role != WorkspaceRole.Viewer)
                })
                .Take(request.BatchSize)
                .ToListAsync(cancellationToken);
            if (page.Count == 0)
                break;
            after = page[^1].WorkspaceId;

            foreach (var candidate in page)
            {
                var seats = PlanCalculator.FromItems(candidate.Items, _catalog)?.Seats;
                if (seats is not { } paid || candidate.Billable <= paid)
                    continue;
                try
                {
                    if (await RaiseAsync(candidate.WorkspaceId, cancellationToken))
                    {
                        raised++;
                        await _grants.RefreshAsync(candidate.WorkspaceId, cancellationToken);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not raise the seats of workspace {WorkspaceId}; retrying next round", candidate.WorkspaceId);
                }
                _db.ClearChanges();
            }
        }
        return raised;
    }

    private async Task<bool> RaiseAsync(string workspaceId, CancellationToken cancellationToken)
    {
        await _prices.EnsureLoadedAsync(_gateway, cancellationToken);
        return await _db.WithLockedBillingAsync(workspaceId, async billing =>
        {
            if (billing.StripeSubscriptionId is not { } subscriptionId ||
                await _gateway.GetSubscriptionAsync(subscriptionId, cancellationToken) is not { } subscription)
                return false;
            _sync.Apply(billing, subscription);
            var billable = await BillableSeats.CountAsync(_db, workspaceId, cancellationToken);
            var seats = PlanCalculator.FromItems(billing.Items, _catalog)?.Seats;
            var now = _time.GetUtcNow().UtcDateTime;
            if (seats is not { } paid || billable <= paid || billing.CurrentPeriodEnd is not { } end || billing.CurrentPeriodStart is not { } start)
            {
                await _db.SaveChangesAsync(cancellationToken);
                return false;
            }
            var beforeRenewal = end - _options.PendingChangeLead <= now;
            if (!beforeRenewal && now - start > AfterRenewalWindow)
            {
                await _db.SaveChangesAsync(cancellationToken);
                return false;
            }

            var target = billing.Items
                .Select(i => _catalog.Billing.FindItem(i.Item) is { PerSeat: true } ? i with { Quantity = billable } : i)
                .ToList();
            if (_catalog.Billing.AnyClosed(target))
                throw new BillingProviderException("A pending plan includes an item closed to renewals.");
            var changes = PlanChanges.Diff(_sync.CurrentItems(subscription), target, _catalog, _prices, _sync.OnDemandItem(subscription));
            var updated = await _gateway.UpdateSubscriptionAsync(subscriptionId,
                new SubscriptionUpdate(changes, beforeRenewal ? "none" : "always_invoice")
                    .WithKey($"seats-{workspaceId}-{end.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}", subscription),
                cancellationToken);
            _sync.Apply(billing, updated);
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogWarning(
                "Workspace {WorkspaceId} had {Billable} billable members on {Paid} paid seats; raised the subscription to {Billable} seats {When}",
                workspaceId, billable, paid, billable, beforeRenewal ? "for the renewal" : "after the renewal, prorated");
            return true;
        }, cancellationToken);
    }
}

/// <summary>
/// Entitlements that change with time instead of a Stripe event (a past-due grace period or retained items running
/// out, or a subscription set to cancel reaching its period end): the claim revision goes up (moving
/// <see cref="WorkspaceBilling.NextEntitlementChangeAt"/> does that), the workspace's members get fresh claims, and the
/// next such moment is recorded.
/// </summary>
public sealed record RefreshTimedEntitlementsCommand(int BatchSize = 100) : IRequest<int>;

public sealed class RefreshTimedEntitlementsCommandHandler : IRequestHandler<RefreshTimedEntitlementsCommand, int>
{
    private readonly IAccountsDbContext _db;
    private readonly BillingOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<RefreshTimedEntitlementsCommandHandler> _logger;

    public RefreshTimedEntitlementsCommandHandler(
        IAccountsDbContext db, IOptions<BillingOptions> options, TimeProvider time, ILogger<RefreshTimedEntitlementsCommandHandler> logger)
    {
        _db = db;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<int> Handle(RefreshTimedEntitlementsCommand request, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var due = await _db.WorkspaceBillings.AsNoTracking()
            .Where(b => b.NextEntitlementChangeAt != null && b.NextEntitlementChangeAt <= now)
            .OrderBy(b => b.NextEntitlementChangeAt).ThenBy(b => b.WorkspaceId) // longest due first, stable batches
            .Select(b => b.WorkspaceId)
            .Take(request.BatchSize)
            .ToListAsync(cancellationToken);
        var refreshed = 0;
        foreach (var workspaceId in due)
        {
            try
            {
                await _db.RetryOnConflictAsync(async _ =>
                {
                    var billing = await _db.WorkspaceBillings.FirstAsync(b => b.WorkspaceId == workspaceId, cancellationToken);
                    billing.UpdateNextEntitlementChange(now, _options.PastDueGracePeriod);
                    await _db.EnqueueWorkspaceClaimSyncAsync(workspaceId, cancellationToken);
                    await _db.SaveChangesAsync(cancellationToken);
                    return true;
                }, cancellationToken);
                refreshed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Could not refresh the entitlements of workspace {WorkspaceId}; retrying next round", workspaceId);
            }
            _db.ClearChanges();
        }
        return refreshed;
    }
}

/// <summary>
/// Reports billable on-demand usage to Stripe's meter (saas-design.md 12.5, billed in arrears): first turns new whole cents of
/// each period into durable reports, then sends unsent reports as meter events (integer cents, idempotent through
/// the event <c>identifier</c>), retrying with backoff.
/// </summary>
/// <returns>How many reports were sent.</returns>
public sealed record ReportOnDemandUsageCommand(int BatchSize = 100) : IRequest<int>;

public sealed class ReportOnDemandUsageCommandHandler : IRequestHandler<ReportOnDemandUsageCommand, int>
{
    /// <summary>Stripe accepts meter events up to 35 days old.</summary>
    public static readonly TimeSpan MaxEventAge = TimeSpan.FromDays(35);

    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly ProductCatalog _catalog;
    private readonly TimeProvider _time;
    private readonly ILogger<ReportOnDemandUsageCommandHandler> _logger;

    public ReportOnDemandUsageCommandHandler(
        IAccountsDbContext db, IBillingGateway gateway, ProductCatalog catalog, TimeProvider time,
        ILogger<ReportOnDemandUsageCommandHandler> logger)
    {
        _db = db;
        _gateway = gateway;
        _catalog = catalog;
        _time = time;
        _logger = logger;
    }

    public async Task<int> Handle(ReportOnDemandUsageCommand request, CancellationToken cancellationToken)
    {
        if (_catalog.Billing.OnDemand is not { } onDemand)
            return 0;
        await QueueAsync(request.BatchSize, cancellationToken);
        return await SendAsync(onDemand.MeterEventName, request.BatchSize, cancellationToken);
    }

    private async Task QueueAsync(int batchSize, CancellationToken cancellationToken)
    {
        var due = await _db.OnDemandPeriods.AsNoTracking()
            .Where(p => p.BilledMicros >= (p.QueuedCents + 1) * OnDemandPeriod.MicrosPerCent)
            // Oldest periods first (Stripe takes meter events up to 35 days old), stable batches.
            .OrderBy(p => p.PeriodStart).ThenBy(p => p.WorkspaceId)
            .Select(p => new { p.WorkspaceId, p.PeriodStart })
            .Take(batchSize)
            .ToListAsync(cancellationToken);
        foreach (var key in due)
        {
            try
            {
                await _db.RetryOnConflictAsync(async _ =>
                {
                    var period = await _db.OnDemandPeriods.FirstAsync(
                        p => p.WorkspaceId == key.WorkspaceId && p.PeriodStart == key.PeriodStart, cancellationToken);
                    if (period.QueueReport(_time.GetUtcNow().UtcDateTime) is { } report)
                        _db.MeterEventReports.Add(report);
                    await _db.SaveChangesAsync(cancellationToken);
                    return true;
                }, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Could not queue the on-demand usage of workspace {WorkspaceId}; retrying next round", key.WorkspaceId);
            }
            _db.ClearChanges();
        }
    }

    private async Task<int> SendAsync(string eventName, int batchSize, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var reports = await _db.MeterEventReports
            .Where(r => r.ReportedAt == null && r.AbandonedAt == null && r.NextAttemptAt <= now)
            .OrderBy(r => r.CreatedAt)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
        var workspaces = reports.Select(r => r.WorkspaceId).Distinct().ToList();
        var customers = await _db.WorkspaceBillings.AsNoTracking()
            .Where(b => workspaces.Contains(b.WorkspaceId) && b.StripeCustomerId != null)
            .ToDictionaryAsync(b => b.WorkspaceId, b => b.StripeCustomerId!, cancellationToken);

        var sent = 0;
        foreach (var report in reports)
        {
            if (now - report.Timestamp > MaxEventAge - TimeSpan.FromHours(1))
            {
                report.Abandon("Older than Stripe accepts for meter events.", now);
                _logger.LogError(LogEvents.CorrectByHand, "On-demand usage report {Identifier} ({Cents} cents) is too old to send; it isn't billed",
                    report.Identifier, report.Cents);
                continue;
            }
            if (!customers.TryGetValue(report.WorkspaceId, out var customer))
            {
                report.RecordFailure("The workspace has no Stripe customer.", now + BillingRetry.Backoff(report.Attempts + 1));
                continue;
            }
            try
            {
                await _gateway.ReportMeterEventAsync(eventName, customer, report.Cents, report.Identifier, report.Timestamp, cancellationToken);
                report.MarkReported(now);
                sent++;
            }
            catch (BillingProviderException ex)
            {
                report.RecordFailure(ex.Message, now + BillingRetry.Backoff(report.Attempts + 1));
                var (level, number) = BillingRetry.Severity(report.Attempts);
                _logger.Log(level, number, "Meter event {Identifier} failed (attempt {Attempt}): {Error}",
                    report.Identifier, report.Attempts, ex.Message);
            }
        }
        await _db.SaveChangesAsync(cancellationToken);
        return sent;
    }
}

/// <summary>
/// Compares each ended period's meter total in Stripe with the cents reported, once all reports are sent and
/// <c>Billing:ReconcileDelay</c> has passed, and logs mismatches.
/// </summary>
public sealed record ReconcileOnDemandCommand(int BatchSize = 20) : IRequest<int>;

public sealed class ReconcileOnDemandCommandHandler : IRequestHandler<ReconcileOnDemandCommand, int>
{
    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly PriceBook _prices;
    private readonly BillingOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ReconcileOnDemandCommandHandler> _logger;

    public ReconcileOnDemandCommandHandler(
        IAccountsDbContext db, IBillingGateway gateway, PriceBook prices, IOptions<BillingOptions> options, TimeProvider time,
        ILogger<ReconcileOnDemandCommandHandler> logger)
    {
        _db = db;
        _gateway = gateway;
        _prices = prices;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<int> Handle(ReconcileOnDemandCommand request, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var cutoff = now - _options.ReconcileDelay;
        var due = await _db.OnDemandPeriods
            .Where(p => p.ReconciledAt == null && p.QueuedCents > 0 && p.PeriodEnd <= cutoff &&
                        !_db.MeterEventReports.Any(r => r.WorkspaceId == p.WorkspaceId && r.PeriodStart == p.PeriodStart &&
                                                        r.ReportedAt == null && r.AbandonedAt == null))
            .OrderBy(p => p.PeriodEnd)
            .Take(request.BatchSize)
            .ToListAsync(cancellationToken);
        if (due.Count == 0)
            return 0;
        await _prices.EnsureLoadedAsync(_gateway, cancellationToken);
        if (_prices.MeterId is not { } meter)
            return 0;

        var workspaces = due.Select(p => p.WorkspaceId).Distinct().ToList();
        var customers = await _db.WorkspaceBillings.AsNoTracking()
            .Where(b => workspaces.Contains(b.WorkspaceId) && b.StripeCustomerId != null)
            .ToDictionaryAsync(b => b.WorkspaceId, b => b.StripeCustomerId!, cancellationToken);
        var done = 0;
        foreach (var period in due)
        {
            if (!customers.TryGetValue(period.WorkspaceId, out var customer))
                continue;
            var start = new DateTime(period.PeriodStart.Ticks / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute, DateTimeKind.Utc);
            var end = new DateTime((period.PeriodEnd.Ticks + TimeSpan.TicksPerMinute - 1) / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute, DateTimeKind.Utc);
            try
            {
                var total = (long)decimal.Round(await _gateway.GetMeterTotalAsync(meter, customer, start, end, cancellationToken));
                if (total != period.QueuedCents)
                    _logger.LogError(LogEvents.CorrectByHand,
                        "On-demand usage of workspace {WorkspaceId} for the period from {PeriodStart:u}: Stripe's meter has {MeterCents} cents, the ledger reported {LedgerCents}",
                        period.WorkspaceId, period.PeriodStart, total, period.QueuedCents);
                else
                    _logger.LogInformation("On-demand usage of workspace {WorkspaceId} for the period from {PeriodStart:u} matches Stripe ({Cents} cents)",
                        period.WorkspaceId, period.PeriodStart, total);
                period.Reconcile(total, now);
                done++;
            }
            catch (BillingProviderException ex)
            {
                _logger.LogWarning("Could not read Stripe's meter total for workspace {WorkspaceId}: {Error}", period.WorkspaceId, ex.Message);
            }
        }
        await _db.SaveChangesAsync(cancellationToken);
        return done;
    }
}

/// <summary>
/// Forgets handled Stripe events older than <see cref="Retention"/>. Stripe stops redelivering after three days, so
/// a duplicate can't arrive that late.
/// </summary>
public sealed record PruneProcessedEventsCommand : IRequest<int>
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
}

public sealed class PruneProcessedEventsCommandHandler : IRequestHandler<PruneProcessedEventsCommand, int>
{
    private readonly IAccountsDbContext _db;
    private readonly TimeProvider _time;

    public PruneProcessedEventsCommandHandler(IAccountsDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task<int> Handle(PruneProcessedEventsCommand request, CancellationToken cancellationToken)
    {
        var cutoff = _time.GetUtcNow().UtcDateTime - PruneProcessedEventsCommand.Retention;
        return await _db.ProcessedStripeEvents.Where(e => e.ProcessedAt < cutoff &&
            (e.ReviewChargeId == null || e.ReviewedAt != null)).ExecuteDeleteAsync(cancellationToken);
    }
}
