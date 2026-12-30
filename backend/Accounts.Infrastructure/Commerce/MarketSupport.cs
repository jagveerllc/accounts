using Accounts.Domain.Common;

namespace Accounts.Infrastructure.Commerce;

public sealed partial class MarketStore
{
    public async Task RequestSupport(string buyer, Guid order, string? reason, string? message, int revision,
        CancellationToken ct)
    {
        if (!_policy.CreatorMarketplace)
            throw DomainException.NotFound("order-not-found","This creator order is unavailable.");
        if (reason is not ("delivery" or "purchase" or "appeal") ||
            message?.Trim() is not { Length: >= 10 and <= 500 } note || message.Length > 500 ||
            message.Any(char.IsControl) || revision < 0 || (reason == "appeal") != (revision > 0))
            throw DomainException.Invalid("validation","Choose a support reason and describe it in 10 to 500 characters.");

        // Only the buyer opens one, once per order, and asks once more after the answer. It never changes a payment or their access.
        var result = await Query("""
            WITH owned AS (
                SELECT id FROM market_orders o WHERE id=$1 AND buyer=$2 AND terms ? 'creator'
                  AND ($3::text<>'delivery' OR o.kind='sale')
                  AND EXISTS (SELECT FROM market_payments WHERE order_id=o.id)
            ), opened AS (
                INSERT INTO market_support_cases(order_id,reason,message,buyer_details)
                SELECT id,$3,$4,true FROM owned WHERE $5=0 ON CONFLICT DO NOTHING RETURNING revision
            ), appealed AS (
                UPDATE market_support_cases s SET message=$4,revision=s.revision+1,buyer_details=true,updated_at=now(),
                  status='appealed',owner_id=NULL,appealed_at=now(),due_at=now()+interval '48 hours'
                FROM owned WHERE s.order_id=owned.id AND s.revision=$5 AND s.appealed_at IS NULL AND s.status='resolved' AND $3='appeal'
                RETURNING s.revision
            )
            SELECT CASE WHEN NOT EXISTS (SELECT FROM owned) THEN 0
              WHEN EXISTS (SELECT FROM opened) OR EXISTS (SELECT FROM appealed) THEN 1 ELSE 2 END
            """,ct,order,buyer,reason,note,revision);
        if (result is 0) throw DomainException.NotFound("order-not-found","This creator order is unavailable.");
        if (result is not 1) throw DomainException.Conflict("support-changed","Refresh this order to see its current case.");
    }
}
