using Accounts.Domain.Common;

namespace Accounts.Infrastructure.Commerce;

public sealed partial class MarketStore
{
    public async Task RequestSupport(string buyer, Guid order, string? reason, string? message, int revision,
        CancellationToken ct)
    {
        if (!_policy.CreatorMarketplace || _policy.Live)
            throw DomainException.NotFound("order-not-found","This creator order is unavailable.");
        if (reason is not ("delivery" or "purchase" or "appeal" or "details") ||
            message?.Trim() is not { Length: >= 10 and <= 500 } note || message.Length > 500 ||
            message.Any(char.IsControl) || revision < 0 || (reason is "appeal" or "details") != (revision > 0))
            throw DomainException.Invalid("validation","Choose a support reason and describe it in 10 to 500 characters.");

        // Authorize against the account and the immutable order. A case is separate from a
        // refund request. It cannot issue credits, modify the journal or change buyer access.
        var result = await Query("""
            WITH owned AS (
                SELECT id FROM market_orders o WHERE id=$1 AND buyer=$2 AND terms ? 'creator'
                  AND ($3::text<>'delivery' OR o.kind='sale')
                  AND EXISTS (SELECT FROM market_payments WHERE order_id=o.id)
            ), opened AS (
                INSERT INTO market_support_cases(order_id,reason,message,buyer_details)
                SELECT id,$3,$4,true FROM owned WHERE $5=0 ON CONFLICT DO NOTHING RETURNING revision
            ), amended AS (
                UPDATE market_support_cases s SET message=$4,revision=s.revision+1,buyer_details=true,updated_at=now(),
                  status=CASE WHEN $3='appeal' THEN 'appealed' ELSE s.status END,
                  owner_id=CASE WHEN $3='details' THEN s.owner_id END,
                  appealed_at=CASE WHEN $3='appeal' THEN now() END,
                  due_at=CASE WHEN $3='appeal' THEN now()+interval '48 hours' ELSE s.due_at END
                FROM owned WHERE s.order_id=owned.id AND s.revision=$5 AND s.appealed_at IS NULL AND (
                  ($3='appeal' AND s.status='resolved') OR
                  ($3='details' AND s.status IN ('open','escalated') AND NOT s.buyer_details))
                RETURNING s.revision
            )
            SELECT CASE WHEN NOT EXISTS (SELECT FROM owned) THEN 0
              WHEN EXISTS (SELECT FROM opened) OR EXISTS (SELECT FROM amended) THEN 1 ELSE 2 END
            """,ct,order,buyer,reason,note,revision);
        if (result is 0) throw DomainException.NotFound("order-not-found","This creator order is unavailable.");
        if (result is not 1) throw DomainException.Conflict("support-changed","Refresh this order to see its current case.");
    }
}
