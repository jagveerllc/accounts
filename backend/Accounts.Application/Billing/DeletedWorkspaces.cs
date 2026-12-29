using Accounts.Application.Abstractions;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Billing;

/// <summary>
/// Closes a workspace's open Stripe Checkout Sessions before it is deleted, so that nothing can be bought for it
/// afterwards: the one the billing row records (a plan) and every open one of its customer (credit packs too).
/// A session that was paid meanwhile stops the deletion (409 <c>checkout-completed</c>): its subscription or credit
/// is on its way, and the person should see it before deleting.
/// </summary>
public sealed class OpenCheckouts
{
    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly BillingOptions _options;

    public OpenCheckouts(IAccountsDbContext db, IBillingGateway gateway, IOptions<BillingOptions> options)
    {
        _db = db;
        _gateway = gateway;
        _options = options.Value;
    }

    /// <summary>Closes the sessions of the locked billing row <paramref name="billing"/>; the caller saves.</summary>
    public async Task CloseAsync(WorkspaceBilling billing, CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return;
        var sessions = new List<string>();
        // A local deadline cannot certify that the session went unpaid. Completed sessions
        // are absent from the provider's open list even while their webhooks are in flight.
        if (billing.CheckoutSessionId is { } recorded)
            sessions.Add(recorded);
        if (billing.StripeCustomerId is { } customer)
            sessions.AddRange(await _gateway.ListOpenCheckoutSessionsAsync(customer, cancellationToken));
        foreach (var session in sessions.Distinct(StringComparer.Ordinal))
        {
            if (!await _gateway.ExpireCheckoutSessionAsync(session, cancellationToken))
                throw DomainException.Conflict("checkout-completed",
                    "A checkout for this workspace has just been paid. Reload its Billing page and check its plan and " +
                    "credit before deleting it.");
        }
        billing.ClearCheckout();
    }

    /// <summary>Closes the sessions of <paramref name="workspaceId"/> under its billing lock, and saves.</summary>
    public async Task CloseAsync(string workspaceId, CancellationToken cancellationToken)
    {
        if (!_options.Enabled ||
            !await _db.WorkspaceBillings.AsNoTracking().AnyAsync(
                b => b.WorkspaceId == workspaceId && (b.StripeCustomerId != null || b.CheckoutSessionId != null), cancellationToken))
            return; // nothing could have been started: no customer, no checkout
        await _db.WithLockedBillingAsync(workspaceId, async billing =>
        {
            await CloseAsync(billing, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
    }
}

/// <summary>
/// Billing of deleted workspaces that still needs Stripe: a subscription that renews (resumed while or after its
/// workspace was deleted) is set to end at its period end again. A deleted workspace keeps a subscription only when it
/// was already ending; what it paid for runs out, nothing renews. Unwanted new subscriptions are refunded and cancelled
/// by the webhook and <see cref="ResolveDuplicateSubscriptionsCommand"/>. Run by the billing worker.
/// </summary>
/// <returns>How many subscriptions were set to end.</returns>
public sealed record SettleDeletedWorkspacesCommand(int BatchSize = 20) : IRequest<int>;

public sealed class SettleDeletedWorkspacesCommandHandler : IRequestHandler<SettleDeletedWorkspacesCommand, int>
{
    private readonly IAccountsDbContext _db;
    private readonly DeletedWorkspaceSubscriptions _subscriptions;
    private readonly BillingOptions _options;
    private readonly ILogger<SettleDeletedWorkspacesCommandHandler> _logger;

    public SettleDeletedWorkspacesCommandHandler(
        IAccountsDbContext db, DeletedWorkspaceSubscriptions subscriptions, IOptions<BillingOptions> options,
        ILogger<SettleDeletedWorkspacesCommandHandler> logger)
    {
        _db = db;
        _subscriptions = subscriptions;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<int> Handle(SettleDeletedWorkspacesCommand request, CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return 0;
        var renewing = await _db.WorkspaceBillings.AsNoTracking()
            .Where(b => b.StripeSubscriptionId != null && !b.CancelAtPeriodEnd &&
                        b.Status != SubscriptionStatus.None && b.Status != SubscriptionStatus.Canceled &&
                        b.Status != SubscriptionStatus.IncompleteExpired &&
                        _db.Workspaces.Any(w => w.Id == b.WorkspaceId && w.DeletedAt != null))
            .OrderBy(b => b.WorkspaceId)
            .Select(b => b.WorkspaceId)
            .Take(request.BatchSize)
            .ToListAsync(cancellationToken);
        var ended = 0;
        foreach (var workspaceId in renewing)
        {
            try
            {
                var outcome = await _db.WithLockedBillingAsync(workspaceId, async billing =>
                {
                    var result = billing.StripeSubscriptionId is { } subscriptionId
                        ? await _subscriptions.SyncAsync(billing, subscriptionId, cancellationToken)
                        : "no-subscription";
                    await _db.SaveChangesAsync(cancellationToken);
                    return result;
                }, cancellationToken);
                if (outcome == DeletedWorkspaceSubscriptions.SetToEnd)
                    ended++;
            }
            catch (BillingProviderException ex)
            {
                _logger.LogWarning("The subscription of deleted workspace {WorkspaceId} isn't set to end yet: {Error}",
                    workspaceId, ex.Message);
            }
            _db.ClearChanges();
        }
        return ended;
    }
}

/// <summary>
/// How a subscription event for a deleted workspace is handled (callers hold the billing row lock). The workspace's
/// recorded subscription is kept in step, and set to end at its period end if it would renew; any other live
/// subscription of its customer started after the deletion, and is recorded to be refunded and cancelled.
/// </summary>
public sealed class DeletedWorkspaceSubscriptions
{
    /// <summary>The recorded subscription would have renewed and is now set to end at its period end.</summary>
    public const string SetToEnd = "deleted-workspace-ending";

    /// <summary>A new subscription for the deleted workspace, recorded to be refunded and cancelled.</summary>
    public const string Unwanted = "deleted-workspace-pending";

    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly SubscriptionSync _sync;
    private readonly TimeProvider _time;
    private readonly ILogger<DeletedWorkspaceSubscriptions> _logger;

    public DeletedWorkspaceSubscriptions(
        IAccountsDbContext db, IBillingGateway gateway, SubscriptionSync sync, TimeProvider time,
        ILogger<DeletedWorkspaceSubscriptions> logger)
    {
        _db = db;
        _gateway = gateway;
        _sync = sync;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Re-reads <paramref name="subscriptionId"/> for the deleted workspace's locked billing row. Returns the outcome:
    /// <see cref="SetToEnd"/>, <see cref="Unwanted"/>, <c>deleted-workspace</c> (nothing to do), or one of
    /// <see cref="SubscriptionSync.SyncAsync"/>'s.
    /// </summary>
    public async Task<string> SyncAsync(WorkspaceBilling billing, string subscriptionId, CancellationToken cancellationToken)
    {
        if (billing.StripeSubscriptionId == subscriptionId)
        {
            var result = await _sync.SyncAsync(billing, subscriptionId, cancellationToken);
            if (result != "applied" || !billing.HasLiveSubscription || billing.CancelAtPeriodEnd)
                return result;
            // Resumed while or after the workspace was deleted: it ends at its period end, as it would have.
            var updated = await _gateway.UpdateSubscriptionAsync(subscriptionId,
                new SubscriptionUpdate([], "none", CancelAtPeriodEnd: true), cancellationToken);
            _sync.Apply(billing, updated);
            _logger.LogWarning("Subscription {SubscriptionId} of deleted workspace {WorkspaceId} would have renewed; it ends at its period end",
                subscriptionId, billing.WorkspaceId);
            return SetToEnd;
        }

        var subscription = await _gateway.GetSubscriptionAsync(subscriptionId, cancellationToken);
        if (subscription is null)
            return "subscription-not-found";
        if (subscription.CustomerId != billing.StripeCustomerId)
            return "customer-mismatch";
        if (!SubscriptionStatuses.FromStripe(subscription.Status).IsLive())
            return "deleted-workspace";
        // Recorded first; the refund and the cancellation follow, and the worker retries them until done.
        if (!await _db.DuplicateSubscriptions.AnyAsync(d => d.SubscriptionId == subscriptionId, cancellationToken))
        {
            _db.DuplicateSubscriptions.Add(DuplicateSubscription.Detect(subscriptionId, billing.WorkspaceId,
                _time.GetUtcNow().UtcDateTime, UnwantedSubscriptionReason.DeletedWorkspace));
            _logger.LogWarning("Subscription {SubscriptionId} started after workspace {WorkspaceId} was deleted; refunding and cancelling it",
                subscriptionId, billing.WorkspaceId);
        }
        return Unwanted;
    }
}

/// <summary>
/// Deletes the Stripe customer of a deleted workspace once nothing is owed or due on it: its name, email, address and
/// payment methods go, while Stripe keeps its invoices and payments. That is
/// <see cref="Retention"/> after the deletion and after its subscription ended (refunds and late meter reports need
/// the customer), with no unwanted subscription left to refund, no on-demand usage left to report or reconcile, and
/// no open invoice (one holds it until <see cref="OpenInvoiceLimit"/> after the deletion). A workspace whose customer
/// isn't ready is looked at again later (<see cref="WorkspaceBilling.CustomerCheckAt"/>). Run by the billing worker.
/// </summary>
/// <returns>How many customers were deleted.</returns>
public sealed record DeleteCustomersOfDeletedWorkspacesCommand(int BatchSize = 20) : IRequest<int>
{
    /// <summary>How long a deleted workspace's customer stays after the deletion, and after its subscription ended.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>How long after the deletion an open invoice keeps the customer.</summary>
    public static readonly TimeSpan OpenInvoiceLimit = TimeSpan.FromDays(90);
}

public sealed class DeleteCustomersOfDeletedWorkspacesCommandHandler
    : IRequestHandler<DeleteCustomersOfDeletedWorkspacesCommand, int>
{
    private static readonly TimeSpan PendingDelay = TimeSpan.FromDays(1);
    private static readonly TimeSpan OpenInvoiceDelay = TimeSpan.FromDays(7);

    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly DeletedWorkspaceSubscriptions _subscriptions;
    private readonly BillingOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<DeleteCustomersOfDeletedWorkspacesCommandHandler> _logger;

    public DeleteCustomersOfDeletedWorkspacesCommandHandler(
        IAccountsDbContext db, IBillingGateway gateway, DeletedWorkspaceSubscriptions subscriptions,
        IOptions<BillingOptions> options, TimeProvider time, ILogger<DeleteCustomersOfDeletedWorkspacesCommandHandler> logger)
    {
        _db = db;
        _gateway = gateway;
        _subscriptions = subscriptions;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<int> Handle(DeleteCustomersOfDeletedWorkspacesCommand request, CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return 0;
        var now = _time.GetUtcNow().UtcDateTime;
        var deletedBefore = now - DeleteCustomersOfDeletedWorkspacesCommand.Retention;
        var due = await _db.WorkspaceBillings.AsNoTracking()
            .Where(b => b.StripeCustomerId != null && b.CustomerDeletedAt == null &&
                        (b.CustomerCheckAt == null || b.CustomerCheckAt <= now) &&
                        _db.Workspaces.Any(w => w.Id == b.WorkspaceId && w.DeletedAt != null && w.DeletedAt <= deletedBefore))
            .OrderBy(b => b.WorkspaceId)
            .Select(b => b.WorkspaceId)
            .Take(request.BatchSize)
            .ToListAsync(cancellationToken);
        var deleted = 0;
        foreach (var workspaceId in due)
        {
            try
            {
                var done = await _db.WithLockedBillingAsync(workspaceId, async billing =>
                {
                    var result = await DeleteAsync(billing, now, cancellationToken);
                    await _db.SaveChangesAsync(cancellationToken);
                    return result;
                }, cancellationToken);
                if (done)
                    deleted++;
            }
            catch (BillingProviderException ex)
            {
                _logger.LogWarning("The Stripe customer of deleted workspace {WorkspaceId} isn't deleted yet: {Error}",
                    workspaceId, ex.Message);
            }
            _db.ClearChanges();
        }
        return deleted;
    }

    private async Task<bool> DeleteAsync(WorkspaceBilling billing, DateTime now, CancellationToken cancellationToken)
    {
        if (billing.StripeCustomerId is not { } customerId || billing.CustomerDeletedAt is not null)
            return false;
        var deletedAt = await _db.Workspaces.AsNoTracking()
            .Where(w => w.Id == billing.WorkspaceId)
            .Select(w => w.DeletedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (deletedAt is not { } workspaceDeletedAt)
            return false;

        if (await WaitUntilAsync(billing, customerId, workspaceDeletedAt, now, cancellationToken) is { } until)
        {
            billing.PostponeCustomerCheck(until);
            return false;
        }

        var customer = await _gateway.GetCustomerAsync(customerId, cancellationToken);
        if (customer is { Deleted: false })
            await _gateway.DeleteCustomerAsync(customerId, cancellationToken);
        billing.MarkCustomerDeleted(now);
        _logger.LogInformation("Deleted Stripe customer {CustomerId} of workspace {WorkspaceId}, deleted on {DeletedAt:u}",
            customerId, billing.WorkspaceId, workspaceDeletedAt);
        return true;
    }

    /// <summary>When to look again, or null when the customer can go now. Database checks first, Stripe's last.</summary>
    private async Task<DateTime?> WaitUntilAsync(
        WorkspaceBilling billing, string customerId, DateTime workspaceDeletedAt, DateTime now, CancellationToken cancellationToken)
    {
        var retention = DeleteCustomersOfDeletedWorkspacesCommand.Retention;
        if (workspaceDeletedAt + retention > now)
            return workspaceDeletedAt + retention;
        // Deleting a customer cancels its subscriptions at once: an ending one runs out first. Past its period end
        // the row may only have missed the webhook that ended it, so Stripe is asked.
        if (billing.HasLiveSubscription && billing.CurrentPeriodEnd is { } end && end > now)
            return end + PendingDelay;
        if (billing is { HasLiveSubscription: true, StripeSubscriptionId: { } subscriptionId })
        {
            await _subscriptions.SyncAsync(billing, subscriptionId, cancellationToken);
            if (billing.HasLiveSubscription)
                return now + PendingDelay;
        }
        if (billing.EndedAt is { } ended && ended + retention > now)
            return ended + retention;

        var workspaceId = billing.WorkspaceId;
        var pending =
            await _db.DuplicateSubscriptions.AnyAsync(
                d => d.WorkspaceId == workspaceId && (d.RefundedAt == null || d.CanceledAt == null), cancellationToken) ||
            await _db.MeterEventReports.AnyAsync(
                r => r.WorkspaceId == workspaceId && r.ReportedAt == null && r.AbandonedAt == null, cancellationToken) ||
            await _db.OnDemandPeriods.AnyAsync(
                p => p.WorkspaceId == workspaceId && p.ReconciledAt == null && p.QueuedCents > 0, cancellationToken);
        if (pending)
            return now + PendingDelay;

        if (workspaceDeletedAt + DeleteCustomersOfDeletedWorkspacesCommand.OpenInvoiceLimit > now)
        {
            var invoices = await _gateway.ListInvoicesAsync(customerId, 100, cancellationToken);
            if (invoices.Any(i => i.Status == "open"))
                return now + OpenInvoiceDelay;
        }
        return null;
    }
}
