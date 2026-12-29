using System.Text.Json;

namespace Accounts.Infrastructure.Commerce;

public sealed partial class MarketStore
{
    /// <summary>
    /// A creator's sales and tips by month (UTC) and by where sales tax was collected for them. Laws on marketplaces, such as
    /// Washington's, give sellers a right to their sales in the state for each month, by the middle of the next one.
    /// </summary>
    public async Task<JsonElement> StatementAsync(string seller, CancellationToken ct) =>
        JsonSerializer.Deserialize<JsonElement>((string)(await Query("""
            SELECT coalesce(jsonb_agg(to_jsonb(q)),'[]'::jsonb)::text FROM (
              SELECT to_char(p.paid_at AT TIME ZONE 'UTC','YYYY-MM') AS month,o.kind,p.tax_region AS region,p.currency,
                count(*)::int AS payments,sum(p.gross-p.tax)::bigint AS net,sum(p.tax)::bigint AS tax,
                sum(coalesce(p.remedy_total,greatest(p.refunded,p.disputed)))::bigint AS returned,sum(p.payable)::bigint AS share
              FROM market_payments p JOIN market_orders o ON o.id=p.order_id
              WHERE o.seller=$1 AND o.terms ? 'creator'
              GROUP BY 1,2,3,4 ORDER BY 1 DESC,2,3 NULLS LAST,4 LIMIT 500
            ) q
            """, ct, seller))!);
}
