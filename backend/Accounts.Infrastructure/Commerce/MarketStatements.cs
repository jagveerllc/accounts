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

    /// <summary>
    /// What a creator sold of one title, and the tips for it, over the last days (UTC) and altogether. Only totals: a creator
    /// never learns who bought or when. Another owner of the workspace gets nothing, because the money isn't theirs.
    /// </summary>
    public async Task<JsonElement> SalesAsync(string seller, string product, string resource, int days, CancellationToken ct) =>
        JsonSerializer.Deserialize<JsonElement>((string)(await Query("""
            SELECT coalesce(jsonb_agg(to_jsonb(q)),'[]'::jsonb)::text FROM (
              SELECT kind,currency,
                jsonb_build_object('count',count(*) FILTER (WHERE recent),'returned',count(*) FILTER (WHERE recent AND returned),
                  'net',coalesce(sum(net) FILTER (WHERE recent),0),'share',coalesce(sum(payable) FILTER (WHERE recent),0)) AS period,
                jsonb_build_object('count',count(*),'returned',count(*) FILTER (WHERE returned),
                  'net',sum(net),'share',sum(payable)) AS "allTime"
              FROM (
                SELECT o.kind,p.currency,p.gross-p.tax AS net,p.payable,
                  coalesce(p.remedy_total,greatest(p.refunded,p.disputed))>0 AS returned,
                  p.paid_at>=(date_trunc('day',now() AT TIME ZONE 'UTC')-make_interval(days=>$4-1)) AT TIME ZONE 'UTC' AS recent
                FROM market_payments p JOIN market_orders o ON o.id=p.order_id
                WHERE o.seller=$1 AND o.product=$2 AND o.resource=$3 AND o.terms ? 'creator'
              ) paid GROUP BY 1,2 ORDER BY 1,2
            ) q
            """, ct, seller, product, resource, days))!);
}
