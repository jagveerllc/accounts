using Accounts.Application.Billing;
using Accounts.Infrastructure.Stripe;

namespace Accounts.Infrastructure.Commerce;

public sealed partial class MarketStore
{
    /// <summary>
    /// Holds a payment for something that is gone for good, for an operator to refund or continue. That it is off sale alone is no evidence.
    /// </summary>
    internal async Task ReviewLoss(string actor, WorkItem item, string evidence, MarketplaceStripe stripe, CancellationToken ct)
    {
        var (charge, payment) = (item.Reference, item.Payment!);
        ChargeState current;
        try
        {
            await stripe.VerifyPlatform(ct);
            current = await stripe.Charge(charge, payment.Tax, null, null, ct);
        }
        catch (Exception ex) when (ex is BillingProviderException or InvalidDataException or HttpRequestException)
        {
            throw RemedyChanged();
        }
        if (current.Pending || current.Disputed != 0 || current.Refund >= current.Amount ||
            current.Refund != payment.Refunded) throw RemedyChanged();
        // Recheck the reviewed snapshot after the provider read. What the buyer asked before, and the answer, stay as they are.
        if (await Query("""
            WITH eligible AS (
              SELECT p.charge FROM market_payments p
              JOIN market_orders o ON o.id=p.order_id
              JOIN market_listings l ON l.product=o.product AND l.resource=o.resource AND l.kind=o.kind
              WHERE p.charge=$1 AND p.revision=$2 AND p.order_id=$3 AND o.kind='sale' AND o.terms ? 'creator'
                AND l.state IN ('paused','suspended') AND l.revision=$4
                AND NOT p.pending AND NOT p.refund_uncertain AND p.hold IS NULL AND p.refund_requested_at IS NULL
                AND NOT p.review AND p.refunded=$12 AND p.refunded<p.gross AND p.disputed=0 AND p.remedy_total IS NULL
                AND p.gross=$5 AND p.currency=$6 AND p.balance_id=$7 AND p.balance_amount=$8 AND p.balance_currency=$9
                AND NOT EXISTS (SELECT FROM market_moves WHERE charge=p.charge AND provider_id IS NULL)
              FOR UPDATE OF p,l
            ), evidence AS (
              INSERT INTO market_audit(actor,action,reference,note)
              SELECT $10,'delivery-review',charge,$11 FROM eligible ON CONFLICT DO NOTHING RETURNING reference
            ), held AS (
              UPDATE market_payments p SET hold='delivery',review=true,released=false,
                review_since=coalesce(review_since,now()),revision=revision+1
              FROM evidence WHERE p.charge=evidence.reference RETURNING charge
            ) SELECT EXISTS(SELECT FROM held)
            """, ct, charge, payment.Revision, item.OrderId!, payment.ListingRevision!, current.Amount, current.Currency, current.BalanceId,
            current.BalanceAmount, current.BalanceCurrency, actor, evidence, current.Refund) is not true)
            throw RemedyChanged();
    }
}
