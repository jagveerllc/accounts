using System.Text.Json;
using Accounts.Application.Billing;
using Accounts.Infrastructure.Stripe;

namespace Accounts.Infrastructure.Commerce;

public sealed partial class MarketStore
{
    // Same upper bound as marketplace-statement.sql. Keep unconfirmed checkouts visible,
    // but never treat a withdrawal by itself as evidence of permanent loss.
    internal async Task<JsonElement[]> TitleOrders(string? product, string? resource, string? charge,
        int offset, int take, CancellationToken ct)
    {
        if (!_policy.CreatorMarketplace) return [];
        var rows = await Query("""
            SELECT coalesce(jsonb_agg(to_jsonb(page)),'[]')::text FROM (
              SELECT 'title' AS kind,o.id AS order_id,coalesce(p.charge,o.id::text) AS reference,
                o.product,o.resource,o.terms->'creator'->>'version' AS version,
                o.terms->'offer'->>'label' AS label,p.currency,p.gross,p.refunded,p.disputed,p.remedy_total,
                p.gross-greatest(p.refunded,p.disputed,p.remedy_total) AS remaining_upper_bound,
                p.refunded>0 AND p.disputed>0 AND p.remedy_total IS NULL AS verify_overlap,
                p.paid_at,p.review,(p.pending OR p.refund_uncertain) AS pending,p.revision,p.tax,l.state AS listing,l.revision AS listing_revision,
                sc.status AS support,sc.revision AS support_revision,
                (SELECT max(created_at) FROM market_audit WHERE reference=p.charge AND action='resolve-refund') AS refund_declined,
                (SELECT max(created_at) FROM market_audit WHERE reference=p.charge AND action='delivery-review') AS last_loss_review,
                (SELECT max(created_at) FROM market_audit WHERE reference=p.charge AND action='release-payment') AS released_at,
                coalesce(l.state IN ('paused','suspended') AND NOT p.pending AND NOT p.refund_uncertain AND NOT p.review
                  AND p.refunded<p.gross AND p.disputed=0
                  AND p.remedy_total IS NULL AND p.refund_requested_at IS NULL AND p.hold IS NULL
                  AND NOT EXISTS(SELECT FROM market_moves m WHERE m.charge=p.charge AND m.provider_id IS NULL),false) AS ready
              FROM market_orders o LEFT JOIN market_payments p ON p.order_id=o.id
              LEFT JOIN market_listings l ON l.product=o.product AND l.resource=o.resource AND l.kind=o.kind
              LEFT JOIN market_support_cases sc ON sc.order_id=o.id
              WHERE o.kind='sale' AND o.terms ? 'creator' AND o.product=ANY($1)
                AND o.terms->>'installation'=$2 AND (o.terms->>'live')::boolean=$3
                AND o.resource ~ '^title-[0-9a-f]{32}$'
                AND (($4::text IS NULL AND o.product=$5 AND o.resource=$6) OR p.charge=$4)
              ORDER BY o.created_at,o.id,p.charge OFFSET $7 LIMIT $8
            ) page
            """, ct, _policy.CreatorProducts, _policy.InstallationId, _policy.Live, charge, product, resource, offset, take);
        return JsonSerializer.Deserialize<JsonElement[]>((string)rows!)!;
    }

    internal async Task ReviewLoss(string actor, JsonElement row, string evidence, MarketplaceStripe stripe, CancellationToken ct)
    {
        var charge = row.GetProperty("reference").GetString()!;
        ChargeState current;
        try
        {
            await stripe.VerifyPlatform(ct);
            current = await stripe.Charge(charge, row.GetProperty("tax").GetInt64(), null, null, ct);
        }
        catch (Exception ex) when (ex is BillingProviderException or InvalidDataException or HttpRequestException)
        {
            throw RemedyChanged();
        }
        if (current.Pending || current.Disputed != 0 || current.Refund >= current.Amount ||
            current.Refund != row.GetProperty("refunded").GetInt64()) throw RemedyChanged();
        // Recheck the reviewed snapshot after the provider read. Keep the original filing,
        // prior refusal and buyer's appeal count untouched. Only reopen an existing case.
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
              FROM evidence WHERE p.charge=evidence.reference RETURNING order_id
            ), reopened AS (
              UPDATE market_support_cases c SET status='escalated',due_at=now()+interval '48 hours',
                response=NULL,owner_id=NULL,updated_at=now(),revision=revision+1
              FROM held WHERE c.order_id=held.order_id AND c.due_at IS NULL
            ) SELECT EXISTS(SELECT FROM held)
            """, ct, charge, row.GetProperty("revision").GetInt32(), row.GetProperty("order_id").GetGuid(),
            row.GetProperty("listing_revision").GetInt32(), current.Amount, current.Currency, current.BalanceId,
            current.BalanceAmount, current.BalanceCurrency, actor, evidence, current.Refund) is not true)
            throw RemedyChanged();
    }
}
