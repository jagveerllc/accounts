using System.Text.Json;
using Accounts.Application.Catalog;

namespace Accounts.Infrastructure.Commerce;

/// <summary>
/// What operators see in Administration: one record for each payment, with its refund request, its transfer, the buyer's question
/// and what happened to it. Beside them stands what has no payment: an event, a checkout or a seller account without an answer.
/// </summary>
public sealed partial class MarketStore
{
    internal sealed record WorkItem(string Kind, string Reference, Guid? OrderId, DateTimeOffset At, bool Waits, DateTimeOffset? Due,
        bool Ready, WorkPayment? Payment, string? Product, string? Resource, string? Version, string? Label, string? Seller, string? Buyer);

    /// <param name="AskedAt">When the buyer asked for a refund that nobody has answered yet.</param>
    /// <param name="DisputeDue">Until when Stripe takes an answer to the bank's dispute. Null once it has one.</param>
    /// <param name="Closing">The seller has stopped selling, and this share alone doesn't reach the payout threshold.</param>
    /// <param name="Lost">The seller's account is gone, and Stripe refused to take their share back.</param>
    /// <param name="Withdrawn">What it bought is off sale, so it can be reviewed as a permanent loss.</param>
    internal sealed record WorkPayment(int Revision, string Currency, long Gross, long Tax, long Refunded, long Disputed, long? RemedyTotal,
        long Payable, long Transferred, long WrittenOff, bool Creator, bool Review, string? Hold, bool Pending, bool Uncertain, bool Guaranteed,
        DateTimeOffset? AskedAt, DateTimeOffset? DisputeDue, WorkMovement? Movement, WorkQuestion? Question, int? ListingRevision, bool Closing, bool Lost, bool Withdrawn)
    {
        /// <summary>The most that the buyer hasn't got back. Refunds and disputes can overlap.</summary>
        public long Left => Gross - Math.Max(Math.Max(Refunded, Disputed), RemedyTotal ?? 0);
        /// <summary>Nothing of it is open at Stripe.</summary>
        public bool Settled => !Pending && !Uncertain && Movement == null;
    }

    /// <summary>A transfer that Stripe hasn't confirmed. Only a stuck one is for an operator.</summary>
    internal sealed record WorkMovement(Guid Id, bool Stuck, bool Ready);
    internal sealed record WorkQuestion(int Revision, string Status, string Message);

    /// <summary>Common table expressions, without parameters. <c>waits</c>: an operator can do something about it now.</summary>
    internal const string WorkSql = """
        payments AS (
          SELECT p.charge,p.order_id,p.paid_at,p.revision,p.currency,p.gross,p.tax,p.refunded,p.disputed,p.remedy_total,p.payable,p.transferred,
            p.written_off,o.terms ? 'creator' AS creator,p.review,p.hold,p.pending,p.refund_uncertain AS uncertain,p.guaranteed_refund AS guaranteed,
            p.dispute_due,state.asked_at,l.revision AS listing_revision,state.closing,state.lost,
            CASE WHEN m.id IS NOT NULL THEN jsonb_build_object('id',m.id,'stuck',m.review,'ready',m.retry_at<=now()) END AS movement,
            CASE WHEN c.due_at IS NOT NULL THEN jsonb_build_object('revision',c.revision,'status',c.status,'message',c.message) END AS question,
            coalesce(o.kind='sale' AND o.terms ? 'creator' AND l.state IN ('paused','suspended') AND open.settled AND NOT p.review AND p.hold IS NULL
              AND p.refund_requested_at IS NULL AND p.refunded<p.gross AND p.disputed=0 AND p.remedy_total IS NULL,false) AS withdrawn,
            coalesce(c.due_at IS NOT NULL OR p.dispute_due IS NOT NULL OR m.review AND m.retry_at<=now() OR state.closing
              OR open.settled AND (p.review OR state.asked_at IS NOT NULL),false) AS waits,
            least(c.due_at,p.dispute_due,CASE WHEN open.settled AND (p.review OR state.asked_at IS NOT NULL)
              THEN coalesce(state.asked_at,p.review_since)+interval '48 hours' END) AS due,
            greatest(CASE WHEN c.due_at IS NOT NULL AND c.status<>'escalated' THEN c.updated_at END,
              CASE WHEN open.settled AND p.review THEN p.review_since END,
              CASE WHEN p.dispute_due IS NOT NULL THEN (SELECT max(j.recorded_at) FROM market_journal j
                WHERE j.charge=p.charge AND j.reference LIKE 'state:%' AND j.cash<0) END) AS came_at
          FROM market_payments p JOIN market_orders o ON o.id=p.order_id
          LEFT JOIN market_moves m ON m.charge=p.charge AND m.provider_id IS NULL
          LEFT JOIN market_support_cases c ON c.order_id=p.order_id
          LEFT JOIN market_listings l ON l.product=o.product AND l.resource=o.resource AND l.kind=o.kind
          CROSS JOIN LATERAL (SELECT NOT p.pending AND NOT p.refund_uncertain AND m.id IS NULL AS settled) open
          CROSS JOIN LATERAL (SELECT
            -- An offer of the operator's own keeps its request in the audit log alone.
            CASE WHEN o.terms ? 'creator' THEN p.refund_requested_at ELSE (
              SELECT r.created_at FROM market_audit r WHERE r.action='refund-request' AND r.reference=p.charge AND p.gross>p.refunded
                AND (p.pending OR greatest(p.disputed,p.remedy_total)<p.gross) AND NOT EXISTS (
                  SELECT FROM market_audit reply WHERE reply.reference=p.charge AND reply.created_at>=r.created_at
                    AND reply.action IN ('resolve-refund','refund-payment'))) END AS asked_at,
            o.terms ? 'creator' AND p.currency='usd' AND open.settled AND NOT p.review AND p.refund_requested_at IS NULL
              AND p.payout_qualified_at IS NULL AND p.payable>p.transferred+p.written_off AND p.release_at<=now() AND (p.disputed=0 OR p.released)
              AND EXISTS (SELECT FROM market_seller_applications a JOIN "Accounts" s ON s."Id"=a.account_id AND s."DeletedAt" IS NULL
                WHERE a.account_id=o.seller AND (a.status='suspended' OR NOT EXISTS (
                  SELECT FROM market_listings x WHERE x.owner_id=o.seller AND x.state='active'))) AS closing,
            o.terms ? 'creator' AND p.currency='usd' AND open.settled AND p.review AND coalesce(p.hold='refused',false)
              AND p.refund_requested_at IS NULL AND NOT p.guaranteed_refund AND p.payable<p.transferred AND p.written_off=0
              AND EXISTS (SELECT FROM "Accounts" s WHERE s."Id"=o.seller AND s."DeletedAt" IS NOT NULL)
              AND coalesce((SELECT a.note FROM market_audit a WHERE a.reference=p.charge AND a.action IN ('review-recovery','reversal-refused')
                ORDER BY a.seq DESC LIMIT 1)=(p.payable-p.transferred)::text,false) AS lost) state
        ), work AS (
          SELECT 'payment' AS kind,charge AS reference,order_id,paid_at AS at,waits,due,true AS ready,to_jsonb(payments) AS payment FROM payments
          UNION ALL
          SELECT 'event',event_id,order_id,received_at,retry_at<=now(),NULL,retry_at<=now(),NULL
            FROM market_inbox WHERE processed_at IS NULL AND attempts>=20
          UNION ALL
          SELECT 'checkout',id::text,id,created_at,true,NULL,true,NULL
            FROM market_orders WHERE NOT closed AND session_id IS NULL AND created_at<=now()-interval '20 hours'
          UNION ALL
          SELECT 'seller',owner_id,NULL,created_at,true,NULL,false,NULL
            FROM market_sellers WHERE stripe_id IS NULL AND created_at<=now()-interval '20 hours'
        )
        """;

    private static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    /// <param name="waiting">Only what waits for an operator, what is due first on top. Otherwise everything, the newest on top.</param>
    /// <param name="query">An order, charge, transfer, account or event, a part of what the work is called, or its product and resource.</param>
    /// <param name="target">The console's ID of one record (<see cref="WorkId"/>).</param>
    internal async Task<WorkItem[]> WorkAsync(bool waiting, string query, int offset, int take, CancellationToken ct, string? target = null)
    {
        var rows = await Query($$"""
            WITH {{WorkSql}}, shown AS (
              SELECT * FROM work UNION ALL
              -- Somebody who left Stripe's page. Only a search finds it.
              SELECT 'order',o.id::text,o.id,o.created_at,false,NULL,false,NULL FROM market_orders o WHERE $2<>'' AND o.kind<>'tip'
                AND NOT EXISTS (SELECT FROM work w WHERE w.order_id=o.id AND w.kind IN ('payment','checkout')))
            SELECT coalesce(jsonb_agg(to_jsonb(page) ORDER BY page.place),'[]')::text FROM (
              SELECT i.*,o.product,o.resource,o.terms->'creator'->>'version' AS version,o.terms->'offer'->>'label' AS label,o.seller,o.buyer,
                row_number() OVER (ORDER BY CASE WHEN $1 THEN coalesce(i.due,i.at) END,i.at DESC,i.reference) AS place
              FROM shown i LEFT JOIN market_orders o ON o.id=i.order_id
              WHERE (i.waits OR NOT $1) AND ($3::text IS NULL OR $3=encode(sha256(convert_to(
                  '{"kind":'||to_json(i.kind)::text||',"reference":'||to_json(i.reference)::text||'}','UTF8')),'hex'))
                AND ($2='' OR $2 IN (i.reference,i.order_id::text,i.payment->'movement'->>'id',o.seller,o.buyer,o.product||' '||o.resource)
                  OR strpos(lower(o.terms->'offer'->>'label'),lower($2))>0)
              ORDER BY place OFFSET $4 LIMIT $5) page
            """, ct, waiting, query, target, offset, take);
        return JsonSerializer.Deserialize<WorkItem[]>((string)rows!, Snake)!;
    }

    /// <summary>Something that happened to a payment. <paramref name="What"/> is an entry of the audit log or one of our own words.</summary>
    /// <param name="Actor">Who did it: an account, or <c>system</c> for the marketplace itself.</param>
    internal sealed record WorkEvent(string Reference, DateTimeOffset At, string What, long? Amount, string? Currency, string? Note,
        string? Actor);

    /// <summary>What happened to these payments (or orders without one), the oldest first.</summary>
    internal async Task<ILookup<string, WorkEvent>> WorkHistoryAsync(string[] references, CancellationToken ct)
    {
        var rows = await Query("""
            WITH shown AS (
              SELECT r AS reference,p.charge,coalesce(p.order_id,o.id) AS order_id FROM unnest($1::text[]) r
              LEFT JOIN market_payments p ON p.charge=r LEFT JOIN market_orders o ON p.charge IS NULL AND o.id::text=r
            ), named AS (
              SELECT reference,charge AS name FROM shown UNION SELECT reference,order_id::text FROM shown
              UNION SELECT s.reference,m.id::text FROM shown s JOIN market_moves m ON m.charge=s.charge
            ), said AS (
              SELECT h.order_id,h.revision,h.updated_at,h.message,h.response,h.buyer_details,h.responder,
                lag(h.message) OVER earlier AS asked,lag(h.response) OVER earlier AS answered
              FROM market_support_history h WHERE h.order_id IN (SELECT order_id FROM shown)
              WINDOW earlier AS (PARTITION BY h.order_id ORDER BY h.revision)
            ), events AS (
              SELECT s.reference,j.recorded_at AS at,j.seq AS place,CASE WHEN j.reference LIKE 'move:%' THEN CASE WHEN j.cash<0 THEN 'sent' ELSE 'taken-back' END
                  WHEN j.cash<0 THEN 'returned' WHEN j.seq=(SELECT min(seq) FROM market_journal WHERE charge=s.charge) THEN 'paid' ELSE 'restored' END AS what,
                abs(j.cash) AS amount,j.currency,NULL AS note,NULL AS actor
                FROM shown s JOIN market_journal j ON j.charge=s.charge WHERE j.cash<>0
              UNION ALL
              SELECT n.reference,a.created_at,a.seq,a.action,NULL,NULL,a.note,a.actor FROM named n JOIN market_audit a ON a.reference=n.name
              UNION ALL
              SELECT s.reference,a.created_at,a.seq,a.action,NULL,NULL,NULL,a.actor FROM market_audit a JOIN market_inbox i ON i.event_id=a.reference
                JOIN shown s ON s.order_id=i.order_id WHERE a.action='retry-event'
              UNION ALL
              SELECT s.reference,h.updated_at,h.revision,'asked',NULL,NULL,h.message,NULL FROM shown s JOIN said h ON h.order_id=s.order_id
                WHERE h.buyer_details AND h.message IS DISTINCT FROM h.asked
              UNION ALL
              SELECT s.reference,h.updated_at,h.revision,'answered',NULL,NULL,h.response,h.responder FROM shown s JOIN said h ON h.order_id=s.order_id
                WHERE h.response IS NOT NULL AND h.response IS DISTINCT FROM h.answered
                  -- A declined refund says the same.
                  AND NOT EXISTS (SELECT FROM market_audit a WHERE a.reference=s.charge AND a.action='resolve-refund' AND a.created_at=h.updated_at)
              UNION ALL
              SELECT s.reference,d."RecordedAt",0,CASE d."Stage" WHEN 'approved' THEN 'noted' ELSE d."Stage" END||' '||d."Action",NULL,NULL,d."Reason",d."ActorId"
                FROM shown s JOIN "StaffDecisions" d ON d."Resource"='marketplace' AND (d."Stage" IN ('rejected','aborted')
                  OR d."Stage"='approved' AND d."Action" IN ('resolve','reply','close') AND d."Reason"<>'') AND d."Target"=encode(sha256(convert_to(
                  '{"kind":"payment","reference":'||to_json(s.reference)::text||'}','UTF8')),'hex'))
            SELECT coalesce(jsonb_agg(to_jsonb(events) ORDER BY at,place),'[]')::text FROM events
            """, ct, (object)references);
        return JsonSerializer.Deserialize<WorkEvent[]>((string)rows!, Snake)!.ToLookup(e => e.Reference);
    }

    internal static string WorkId(WorkItem item) => CatalogProposal.Digest(new { kind = item.Kind, reference = item.Reference });
}
