using Accounts.Application.Abstractions;
using Accounts.Domain.Billing;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Accounts.Application.Billing;

/// <summary>A local deadline only schedules the read. The provider must prove expiry without a payment.</summary>
internal static class AbandonedCheckout
{
    public static bool Clear(WorkspaceBilling billing, StripeCheckoutSession? session)
    {
        if (session is not { Mode: "subscription", Status: "expired", PaymentStatus: "unpaid",
                SubscriptionId: null, PaymentIntentId: null } ||
            billing.CheckoutSessionId == null || billing.CheckoutSessionId != session.Id ||
            billing.StripeCustomerId == null || billing.StripeCustomerId != session.CustomerId ||
            billing.WorkspaceId != session.ClientReferenceId || billing.WorkspaceId != session.Metadata.GetValueOrDefault("workspace_id"))
            return false;
        billing.ClearCheckout();
        return true;
    }
}

/// <summary>Revisit missed or previously ignored expiration events. Cursor advances past unresolved sessions.</summary>
public sealed record ReconcileAbandonedCheckoutsCommand : IRequest<int>
{
    internal string? After { get; set; }
}

public sealed class ReconcileAbandonedCheckoutsHandler(IAccountsDbContext db, IBillingGateway gateway, TimeProvider clock,
    ILogger<ReconcileAbandonedCheckoutsHandler> logger) : IRequestHandler<ReconcileAbandonedCheckoutsCommand, int>
{
    public async Task<int> Handle(ReconcileAbandonedCheckoutsCommand request, CancellationToken ct)
    {
        const int batch = 25;
        var now = clock.GetUtcNow().UtcDateTime;
        var after = request.After;
        var rows = await db.WorkspaceBillings.AsNoTracking()
            .Where(b => b.CheckoutSessionId != null && b.CheckoutExpiresAt <= now &&
                (after == null || string.Compare(b.WorkspaceId, after) > 0))
            .OrderBy(b => b.WorkspaceId).Select(b => new { b.WorkspaceId, b.CheckoutSessionId }).Take(batch).ToListAsync(ct);
        var count = 0;
        foreach (var row in rows)
        {
            try
            {
                var session = await gateway.GetCheckoutSessionAsync(row.CheckoutSessionId!, ct);
                if (session?.Id != row.CheckoutSessionId || session?.Status != "expired") continue;
                if (await db.WithLockedBillingAsync(row.WorkspaceId, async billing =>
                {
                    if (!AbandonedCheckout.Clear(billing, session)) return false;
                    await db.SaveChangesAsync(ct);
                    return true;
                }, ct)) count++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not reconcile checkout for {WorkspaceId}. Retrying later", row.WorkspaceId);
            }
            finally
            {
                db.ClearChanges();
            }
        }
        request.After = rows.Count == batch ? rows[^1].WorkspaceId : null;
        return count;
    }
}
