using Accounts.Application.Billing;
using Accounts.Domain.Common;
using Accounts.Infrastructure.Stripe;
using Npgsql;

namespace Accounts.Infrastructure.Commerce;

public sealed partial class MarketStore
{
    private sealed record DisputeDecision(string Actor, int Revision, long Total, string Evidence, Guid Dispatch);

    private static DomainException RemedyChanged() => DomainException.Conflict("payment-changed",
        "Recheck the refund and dispute evidence against the current payment before deciding.");

    // Requested and independently approved by MarketplaceResource. No Stripe mutation or
    // additional refund. A provider read occurs before the accounting transaction starts.
    internal async Task ReconcileDispute(string actor, string charge, int revision, long total, string evidence,
        Guid dispatch, MarketplaceStripe stripe, CancellationToken ct)
    {
        var payment = await Reviewed(charge, revision, ct);
        var order = await OrderAsync(payment.Order, ct) ?? throw RemedyChanged();
        if (_policy.Live || order.Terms.Live || order.Terms.Creator == null ||
            order.Terms.Installation != _policy.InstallationId || payment.Disputed <= 0 ||
            Math.Max(payment.Refunded, payment.Disputed) >= payment.Gross ||
            total < Math.Max(payment.Refunded, payment.Disputed) || total > payment.Gross ||
            total - payment.Disputed > payment.Refunded)
            throw RemedyChanged();
        ChargeState current;
        try
        {
            await stripe.VerifyPlatform(ct);
            current = await stripe.Charge(charge, payment.Gross - order.Terms.Offer.Amount, null, null, ct);
        }
        catch (Exception ex) when (ex is BillingProviderException or InvalidDataException or HttpRequestException)
        {
            throw RemedyChanged();
        }
        await Apply(order, current, ct, new(actor, revision, total, evidence, dispatch));
    }

    // Under Apply's row lock, reuse evidence only while the same final Stripe objects
    // remain. Failed or replaced refunds and reopened disputes invalidate the decision.
    private static async Task<long?> ReviewedRemedy(NpgsqlConnection db, ChargeState c, DisputeDecision? decision,
        CancellationToken ct)
    {
        if (c.Pending || c.Disputed == 0 || c.RemedyEvidence == null)
        {
            if (decision != null) throw RemedyChanged();
            return null;
        }
        await using var read = Sql(db, """
            SELECT remedy_total,revision,review,EXISTS(
                SELECT FROM market_moves m WHERE m.charge=p.charge AND m.provider_id IS NULL)
            FROM market_payments p WHERE charge=$1 AND gross=$2 AND refunded=$3 AND disputed=$4
                AND remedy_evidence=$5 AND NOT pending FOR UPDATE
            """, c.Id, c.Amount, c.Refund, c.Disputed, c.RemedyEvidence);
        await using (var row = await read.ExecuteReaderAsync(ct))
        {
            if (decision == null)
                return await row.ReadAsync(ct) && !row.IsDBNull(0) ? row.GetInt64(0) : null;
            if (!await row.ReadAsync(ct) || row.GetInt32(1) != decision.Revision ||
                !row.GetBoolean(2) || row.GetBoolean(3)) throw RemedyChanged();
        }
        await using var audit = Sql(db, """
            INSERT INTO market_audit(actor,action,reference,note) VALUES($1,'reconcile-dispute',$2,$3)
            """, decision.Actor, c.Id,
            $"Evidence {decision.Evidence}, dispatch {decision.Dispatch:N}, refund {c.Refund}, dispute {c.Disputed}, distinct {decision.Total}, remaining {c.Amount-decision.Total} {c.Currency} minor units.");
        await audit.ExecuteNonQueryAsync(ct);
        return decision.Total;
    }
}
