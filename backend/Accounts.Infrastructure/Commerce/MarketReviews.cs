using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Accounts.Application.Billing;
using Accounts.Domain.Common;
using Accounts.Infrastructure.Stripe;

namespace Accounts.Infrastructure.Commerce;

/// <summary>What waits for an operator, and the operator's decisions (docs/marketplace.md, "Decide held payments").</summary>
public sealed partial class MarketStore
{
    // Legacy requests identify the order, not a particular charge. Keep one entry for the
    // operator to check manually, even if the subscription has since renewed.
    private const string RefundRequests = """
        WITH requests AS (
          SELECT a.reference,coalesce(p.order_id,o.id) AS order_id,a.created_at,
            coalesce(p.guaranteed_refund,false) AS guaranteed,coalesce(p.pending OR p.refund_uncertain,false) AS pending
          FROM market_audit a
          LEFT JOIN market_payments p ON p.charge=a.reference
          LEFT JOIN market_orders o ON p.charge IS NULL AND o.id::text=a.reference
          WHERE a.action='refund-request' AND ((p.gross>p.refunded AND (p.pending OR greatest(p.disputed,p.remedy_total)<p.gross)) OR o.id IS NOT NULL)
            AND NOT EXISTS (SELECT FROM market_audit reply WHERE reply.reference=a.reference
              AND reply.created_at>=a.created_at AND (reply.action='resolve-refund' OR (reply.action='refund-payment' AND p.refund_requested_at IS NULL))))
        """;

    // Use the operator queue's exact predicate, including legacy order-based requests.
    // The SQL is constant. The shutdown flag and product keys are bound as query parameters.
    public static Task<bool> HasOutstandingPurchasesAsync(DbContext db, string[] affected, bool all, CancellationToken ct) =>
        db.Database.SqlQueryRaw<bool>(RefundRequests + """
                SELECT EXISTS (
                    SELECT FROM market_orders o
                    WHERE ({0} OR o.product=ANY({1})) AND (
                        NOT o.closed AND (o.subscription IS NOT NULL OR
                            NOT EXISTS (SELECT FROM market_payments WHERE order_id=o.id))
                        OR EXISTS (SELECT FROM requests WHERE order_id=o.id)
                        OR EXISTS (SELECT FROM market_support_cases c WHERE c.order_id=o.id AND c.due_at IS NOT NULL)
                        OR EXISTS (SELECT FROM market_inbox WHERE order_id=o.id AND processed_at IS NULL)
                        OR EXISTS (SELECT FROM market_payments p WHERE p.order_id=o.id AND (
                            p.entitled AND (p.valid_until IS NULL OR p.valid_until>now())
                            OR p.review OR p.pending OR p.refund_uncertain OR p.payable<>p.transferred+p.written_off
                            OR EXISTS (SELECT FROM market_moves m WHERE m.charge=p.charge AND
                                (m.review OR m.provider_id IS NULL)))))
                ) OR ({0} AND EXISTS (SELECT FROM market_inbox WHERE processed_at IS NULL)) AS "Value"
                """, all, affected).SingleAsync(ct);

    /// <summary>Close a request after reviewing it in Stripe. This never moves money or releases a payment hold.</summary>
    public async Task<bool> ResolveRefund(string actor,string reference,string reason,CancellationToken ct) =>
        await Query($"""
            {RefundRequests}, reviewed AS (
              UPDATE market_payments p SET refund_requested_at=NULL,revision=revision+1
              FROM requests r WHERE p.charge=r.reference AND r.reference=$2 AND NOT r.guaranteed AND NOT r.pending
                AND NOT p.pending AND NOT p.refund_uncertain
                AND p.refund_requested_at IS NOT NULL AND NOT p.guaranteed_refund
            )
            INSERT INTO market_audit(actor,action,reference,note)
            SELECT $1,'resolve-refund',reference,$3 FROM requests WHERE reference=$2 AND NOT guaranteed AND NOT pending
            ON CONFLICT DO NOTHING RETURNING seq
            """,ct,actor,reference,reason) is long;

    /// <summary>Everything the worker can't settle by itself, oldest first.</summary>
    public async Task<JsonElement> Queue(CancellationToken ct, bool readiness = false,
        string[]? charges = null, string? target = null, string? reference = null)
    {
        // A title page supplies charge IDs. Rechecks have only the console's opaque
        // ID, the digest of the compact kind/reference JSON in MarketplaceResource.Id.
        // Apply both selectors before the ordinary queue's oldest-first bound.
        var pending = await Query($$"""
            {{RefundRequests}}
            SELECT coalesce(jsonb_agg(CASE WHEN $1 THEN to_jsonb(q)
                ELSE to_jsonb(q)-'ready'-'retry_after' END),'[]'::jsonb)::text FROM (
              SELECT * FROM (
              SELECT 'event' AS kind,event_id AS reference,order_id,attempts,received_at AS since,NULL::jsonb AS payment,
                  retry_at <= now() AS ready, retry_at AS retry_after
                FROM market_inbox WHERE processed_at IS NULL AND attempts>=20
              UNION ALL
              SELECT 'movement',m.id::text,p.order_id,0,m.created_at,NULL,m.retry_at <= now(),m.retry_at FROM market_moves m
                JOIN market_payments p ON p.charge=m.charge WHERE m.review AND m.provider_id IS NULL
              UNION ALL
              SELECT 'payment',p.charge,p.order_id,0,coalesce(p.review_since,p.checked_at),jsonb_build_object(
                  'label',o.terms->'offer'->>'label','refundRequested',p.refund_requested_at IS NOT NULL,
                  'guaranteedRefund',p.guaranteed_refund,'creatorDispute',(o.terms ? 'creator' AND p.disputed>0),'reason',CASE
                    WHEN p.pending OR p.refund_uncertain THEN 'pending' WHEN p.hold IS NOT NULL THEN p.hold
                    WHEN p.guaranteed_refund THEN 'full-refund-requested'
                    WHEN p.refund_requested_at IS NOT NULL THEN 'refund-exception'
                    WHEN p.refunded>0 AND p.disputed>0 THEN 'refund-and-dispute'
                    WHEN p.disputed>0 THEN 'partial-dispute' ELSE 'partial-refund' END,
                  'currency',p.currency,'gross',p.gross,'refunded',p.refunded,'disputed',p.disputed,
                  'confirmedRemedy',p.remedy_total,'creatorShare',p.payable,'transferred',p.transferred,'writtenOff',p.written_off,'revision',p.revision),
                  p.review AND NOT p.pending AND NOT p.refund_uncertain AND NOT EXISTS
                    (SELECT FROM market_moves m WHERE m.charge=p.charge AND m.provider_id IS NULL), NULL
                FROM market_payments p JOIN market_orders o ON o.id=p.order_id WHERE p.review OR p.pending OR p.refund_uncertain
              UNION ALL
              SELECT 'checkout',id::text,id,0,created_at,NULL,true,NULL FROM market_orders
                WHERE NOT closed AND session_id IS NULL AND created_at<=now()-interval '20 hours'
              UNION ALL
              SELECT 'seller',owner_id,NULL,0,created_at,NULL,false,NULL FROM market_sellers
                WHERE stripe_id IS NULL AND created_at<=now()-interval '20 hours'
              UNION ALL
              SELECT 'refund-request',reference,order_id,0,created_at,NULL,NOT guaranteed AND NOT pending,NULL FROM requests
              ) items
              WHERE ($2::text[] IS NULL OR kind='payment' AND reference=ANY($2))
                AND ($3::text IS NULL OR encode(sha256(convert_to(
                  '{"kind":'||to_json(kind)::text||',"reference":'||to_json(reference)::text||'}','UTF8')),'hex')=$3)
              ORDER BY (reference=$4 OR order_id::text=$4) DESC NULLS LAST,since LIMIT 200
            ) q
            """,ct,readiness,charges,target,reference);
        return JsonSerializer.Deserialize<JsonElement>((string)pending!);
    }

    private sealed record Held(Guid Order, long Gross, long Refunded, long Disputed);

    /// <summary>The payment an operator decides on, exactly as they saw it (<paramref name="revision"/>).</summary>
    private async Task<Held> Reviewed(string charge,int revision,CancellationToken ct)
    {
        await using var db = await Open(ct);
        await using var cmd = Sql(db,"""
            SELECT order_id,gross,refunded,revision,pending OR refund_uncertain,
              EXISTS(SELECT FROM market_moves m WHERE m.charge=p.charge AND m.provider_id IS NULL),disputed
            FROM market_payments p WHERE charge=$1 AND review
            """,charge);
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct))
            throw DomainException.NotFound("payment-not-held","This payment isn't waiting for a decision.");
        if (row.GetBoolean(4))
            throw DomainException.Conflict("payment-pending","A refund or dispute of this payment is still open at Stripe. Decide when it has ended.");
        if (row.GetBoolean(5))
            throw DomainException.Conflict("transfer-unconfirmed","A transfer of this payment is unconfirmed. Look it up in Stripe first.");
        if (row.GetInt32(3) != revision)
            throw DomainException.Conflict("payment-changed","This payment changed since you loaded it. Check the amounts and decide again.");
        return new(row.GetGuid(0),row.GetInt64(1),row.GetInt64(2),row.GetInt64(6));
    }

    /// <summary>
    /// Settles a held payment at its current amounts: the next round sends the creator what is still due, or takes back
    /// what was sent too much. Holds until the amounts change.
    /// </summary>
    public async Task ReleasePayment(string actor,string charge,int revision,string reason,CancellationToken ct)
    {
        await Reviewed(charge,revision,ct);
        if (await Query("""
            WITH decided AS (
              UPDATE market_payments p SET review=false,hold=NULL,released=true,review_since=NULL,retry_at=now()
              WHERE charge=$1 AND revision=$2 AND review AND NOT pending AND NOT refund_uncertain AND refund_requested_at IS NULL
                AND (refunded=0 OR disputed=0 OR greatest(refunded,disputed)=gross OR remedy_total IS NOT NULL
                  OR NOT EXISTS(SELECT FROM market_orders o WHERE o.id=p.order_id AND o.terms ? 'creator'))
                AND NOT EXISTS(SELECT FROM market_moves m WHERE m.charge=p.charge AND m.provider_id IS NULL)
              RETURNING charge)
            INSERT INTO market_audit(actor,action,reference,note) SELECT $3,'release-payment',charge,$4 FROM decided RETURNING seq
            """,ct,charge,revision,actor,reason) is not long)
            throw DomainException.Conflict("payment-changed","This payment changed since you loaded it. Check the amounts and decide again.");
    }

    /// <summary>
    /// Refunds the buyer what is left of a held payment. The refund ends their access, and the next round takes back what
    /// the creator already received. Asking again after a lost answer refunds nothing twice: the key names the revision.
    /// </summary>
    public async Task RefundPayment(string actor,string charge,int revision,string reason,MarketplaceStripe stripe,CancellationToken ct)
    {
        var payment = await Reviewed(charge,revision,ct);
        if (payment.Gross <= payment.Refunded)
            throw DomainException.Conflict("payment-refunded","This payment is refunded already. Release it to settle the creator's share.");
        var order = await OrderAsync(payment.Order,ct) ?? throw new InvalidDataException("Unmapped order.");
        if (order.Terms.Creator != null && payment.Disputed > 0)
            throw DomainException.Conflict("payment-changed","Reconcile chargebacks with the provider before any additional refund.");
        if (order.Terms.Live != _policy.Live || order.Terms.Installation != _policy.InstallationId)
            throw new InvalidDataException("Order belongs to another Stripe context.");
        await stripe.VerifyPlatform(ct);
        try
        {
            await stripe.Refund(charge,payment.Gross-payment.Refunded,revision.ToString(System.Globalization.CultureInfo.InvariantCulture),ct);
        }
        catch (BillingProviderException ex) when (ex.Refused)
        {
            throw DomainException.Conflict("refund-refused",$"Stripe refused the refund{(ex.Code is { } code ? $" ({code})" : "")}. Check the payment in Stripe.");
        }
        catch (Exception ex) when (ex is BillingProviderException or InvalidDataException)
        {
            // A lost answer can still mean money moved. Keep the hold and the original
            // revision (Stripe idempotency key) until a fresh provider read settles it.
            await Query("""
                UPDATE market_payments SET refund_uncertain=true,observed_at=now()
                WHERE charge=$1 AND revision=$2
                """,ct,charge,revision);
            throw;
        }
        // Submission alone is not settlement. Block another payment decision if the
        // immediate refresh fails, without overwriting a webhook that got here first.
        await Query("""
            WITH decided AS (
              UPDATE market_payments SET hold=NULL,pending=true,observed_at=now()
              WHERE charge=$1 AND revision=$4)
            INSERT INTO market_audit(actor,action,reference,note) VALUES($2,'refund-payment',$1,$3) RETURNING seq
            """,ct,charge,actor,reason,revision);
        try { await Refresh(stripe,order,charge,ct); }
        catch (Exception ex) when (ex is BillingProviderException or InvalidDataException)
        {
            // The refund stands. Its webhook or the daily check brings the amounts.
        }
    }

    private async Task<(Move Move,Order Order,DateTimeOffset Since,bool Settled)?> Uncertain(Guid id,CancellationToken ct)
    {
        Move move;
        Guid orderId;
        DateTimeOffset since;
        bool settled;
        await using (var db = await Open(ct))
        await using (var command = Sql(db,"""
            SELECT m.charge,m.amount,m.transfer_ref,m.currency,m.settlement,p.order_id,m.from_balance,m.created_at,m.retry_at<=now()
            FROM market_moves m JOIN market_payments p ON m.charge=p.charge
            WHERE m.id=$1 AND m.provider_id IS NULL AND m.review
            """,id))
        await using (var r = await command.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) return null;
            move = new(id,r.GetString(0),r.GetInt64(1),r.IsDBNull(2)?null:r.GetString(2),r.GetString(3),r.GetInt64(4),r.GetBoolean(6));
            orderId = r.GetGuid(5);
            since = r.GetFieldValue<DateTimeOffset>(7);
            settled = r.GetBoolean(8);
        }
        var order = await OrderAsync(orderId,ct) ?? throw new InvalidDataException("Unmapped order.");
        return order.Terms.Live == _policy.Live && order.Terms.Installation == _policy.InstallationId 
            ? (move,order,since,settled) : null;
    }

    // The operator supplies evidence, never an amount, destination or decision to send money again.
    public async Task<bool> ConfirmMovement(string actor,Guid id,string providerId,MarketplaceStripe stripe,CancellationToken ct)
    {
        if (await Uncertain(id,ct) is not var (saved,order,_,_)) return false;
        await stripe.VerifyMovement(id,providerId,saved.Reverse,order.Terms.CreatorAccount,saved.Charge,
            saved.FromBalance,saved.Settlement,saved.Currency,ct);
        await Complete(saved,providerId,ct,actor);
        return true;
    }

    /// <summary>
    /// Looks an uncertain transfer up in Stripe. Found: it is confirmed. Not in Stripe's list, five minutes or more after
    /// the last attempt: it never happened, so it is forgotten and its payment held, for an operator to release or
    /// refund. Null when the transfer isn't uncertain.
    /// </summary>
    public async Task<bool?> LookUpMovement(string actor,Guid id,MarketplaceStripe stripe,CancellationToken ct)
    {
        if (await Uncertain(id,ct) is not var (saved,order,since,settled)) return null;
        if (!settled)
            throw DomainException.Conflict("transfer-pending","The last attempt was only minutes ago. Look again in five minutes.");
        // An hour of slack for clocks that differ.
        var found = await stripe.FindMovement(id,saved.Reverse,order.Terms.CreatorAccount,since.AddHours(-1),ct);
        if (found != null) return await ConfirmMovement(actor,id,found,stripe,ct) ? true : null;
        await Refuse(saved,"not in Stripe",ct);
        await Query("INSERT INTO market_audit(actor,action,reference) VALUES($1,'transfer-missing',$2) RETURNING seq",ct,actor,id.ToString());
        return false;
    }
}
