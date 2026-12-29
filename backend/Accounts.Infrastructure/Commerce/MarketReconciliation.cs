using System.Text.Json;
using Accounts.Infrastructure.Stripe;

namespace Accounts.Infrastructure.Commerce;

public sealed partial class MarketStore
{
    // Re-read missing notifications, renewals and old charges. Each worker pass adds bounded work.
    public async Task ScheduleRechecks(CancellationToken ct)
    {
        await Query("DELETE FROM market_permits WHERE expires_at<=now()",ct);
        await Query("DELETE FROM market_quotes WHERE expires_at<=now()",ct);
        // A policy change invalidates unpaid checkout terms even if the last admission
        // check just finished. Schedule one immediate pass per stale order, never reset
        // an in-flight check or mutate the terms on an existing provider session.
        await Query("""
            INSERT INTO market_inbox(event_id,order_id)
            SELECT 'retire-terms-'||o.id::text,o.id FROM market_orders o
            JOIN market_creator_policy p ON p.singleton
            WHERE NOT o.closed AND o.terms ? 'creator' AND o.session_id IS NOT NULL
              AND o.terms->'creator'->'policy'->>'revision' IS DISTINCT FROM p.revision::text
              AND NOT EXISTS (SELECT FROM market_payments WHERE order_id=o.id)
              AND NOT EXISTS (SELECT FROM market_inbox WHERE event_id='retire-terms-'||o.id::text)
            ORDER BY o.created_at LIMIT 5 ON CONFLICT DO NOTHING
            """,ct);
        // Watch a bounded set of unpaid creator sessions. Re-arm completed checks only, preserving
        // the delay and attempt count of work already running, awaiting retry or held for review.
        await Query("""
            INSERT INTO market_inbox(event_id,order_id)
            SELECT 'close-listing-'||o.id::text,o.id FROM market_orders o
            LEFT JOIN market_inbox i ON i.event_id='close-listing-'||o.id::text
            WHERE NOT o.closed AND o.terms ? 'creator' AND o.session_id IS NOT NULL
              AND (i.event_id IS NULL OR i.processed_at<=now()-interval '1 minute')
              AND NOT EXISTS (SELECT FROM market_payments p WHERE p.order_id=o.id)
            ORDER BY i.processed_at NULLS FIRST,o.created_at LIMIT 5
            ON CONFLICT(event_id) DO UPDATE SET processed_at=NULL,retry_at=now(),attempts=0,received_at=now()
              WHERE market_inbox.processed_at<=now()-interval '1 minute'
            """, ct);
        // A lost response must not strand a sales reservation after the seller reprices it.
        // The event ID, the inbox retry ceiling and the dispatch-time deadline all bound replay.
        await Query("""
            INSERT INTO market_inbox(event_id,order_id)
            SELECT 'recover-creator-'||o.id::text,o.id FROM market_orders o
            WHERE NOT o.closed AND o.terms ? 'creator' AND o.session_id IS NULL
              AND o.created_at<=now()-interval '5 minutes' AND o.created_at>now()-interval '20 hours'
              AND NOT EXISTS (SELECT FROM market_inbox WHERE event_id='recover-creator-'||o.id::text)
            ORDER BY o.created_at LIMIT 5 ON CONFLICT DO NOTHING
            """, ct);
        // Unmatched reversals may belong to ordinary workspace billing. A later first
        // receipt still reads the full Stripe charge including all historical adjustments.
        await Query("""
            DELETE FROM market_inbox i WHERE order_id IS NULL AND received_at<now()-interval '30 days'
              AND NOT EXISTS (SELECT FROM market_payments p WHERE p.charge=i.charge)
            """,ct);
        // A closure revokes pending purchase permits, without deleting the payment history.
        // Expire pending checkout sessions or cancel renewals through the normal reconciliation queue.
        if (catalog != null)
        {
            var closed = catalog.Products.Values.Where(p => !p.AcceptsSales).Select(p => p.Key).ToArray();
            if (closed.Length != 0)
            {
                await Query("DELETE FROM market_permits WHERE product=ANY($1)", ct, (object)closed);
                await Query("""
                    INSERT INTO market_inbox(event_id,order_id)
                    SELECT 'close-' || o.id::text || '-' || coalesce(o.subscription,'checkout'),o.id
                    FROM market_orders o WHERE NOT o.closed AND o.product=ANY($1) AND o.session_id IS NOT NULL
                    AND (o.subscription IS NOT NULL OR NOT EXISTS (SELECT 1 FROM market_payments WHERE order_id=o.id))
                    ON CONFLICT DO NOTHING
                    """, ct, (object)closed);
            }
        }
        await Query("""
            WITH claimed AS (
                UPDATE market_orders SET inspect_at=now()+interval '1 day' WHERE id IN (
                  SELECT id FROM market_orders WHERE NOT closed AND inspect_at<=now() AND session_id IS NOT NULL
                  AND (subscription IS NOT NULL OR NOT EXISTS (SELECT 1 FROM market_payments WHERE order_id=market_orders.id))
                  ORDER BY inspect_at LIMIT 5 FOR UPDATE SKIP LOCKED) RETURNING id)
            INSERT INTO market_inbox(event_id,order_id)
            SELECT 'order-'||id||'-'||(now()::date)::text,id FROM claimed ON CONFLICT DO NOTHING
            """,ct);
        await Query("""
            WITH claimed AS (
                UPDATE market_payments SET checked_at=now() WHERE charge IN (
                  SELECT charge FROM market_payments WHERE checked_at<=now()-interval '1 day'
                  ORDER BY checked_at LIMIT 5 FOR UPDATE SKIP LOCKED) RETURNING order_id,charge)
            INSERT INTO market_inbox(event_id,order_id,charge)
            SELECT 'charge-'||charge||'-'||(now()::date)::text,order_id,charge FROM claimed ON CONFLICT DO NOTHING
            """,ct);
        await Query("""
            INSERT INTO market_audit(actor,action,reference)
            SELECT 'system','resolve-session',id::text FROM market_orders WHERE session_id IS NULL
              AND NOT closed AND created_at<=now()-interval '20 hours'
            ON CONFLICT DO NOTHING
            """,ct);
    }

    public async Task<bool> CheckPayouts(MarketplaceStripe stripe,CancellationToken ct)
    {
        var seller = await Query("""
            UPDATE market_sellers SET payouts_due=now()+interval '6 hours' WHERE owner_id=(
                SELECT owner_id FROM market_sellers WHERE stripe_id IS NOT NULL AND payouts_due<=now()
                ORDER BY payouts_due LIMIT 1 FOR UPDATE SKIP LOCKED)
            RETURNING stripe_id
            """,ct);
        if (seller is not string account) return false;
        var cursor = await Query("SELECT payout_cursor FROM market_sellers WHERE stripe_id=$1",ct,account) as string;
        var page = await stripe.Payouts(account,ct,cursor);
        await SavePayouts(account,page,ct);
        var next = Cursor(page,cursor);
        await Query("""
            UPDATE market_sellers SET payout_cursor=$2::text,
              payouts_due=CASE WHEN $2::text IS NULL THEN now()+interval '6 hours' ELSE now()+interval '10 seconds' END
            WHERE stripe_id=$1
            """,ct,account,next);
        return true;
    }

    private static string? Cursor(JsonElement page,string? previous)
    {
        if (!page.GetProperty("has_more").GetBoolean()) return null;
        var id = MarketplaceStripe.Text(page.GetProperty("data").EnumerateArray().LastOrDefault(),"id");
        if (id == null || id == previous) throw new InvalidDataException("Provider cursor did not advance.");
        return id;
    }

    private async Task ScheduleInvoices(MarketplaceStripe stripe,Guid id,string subscription,CancellationToken ct)
    {
        var previous = await Query("SELECT invoice_cursor FROM market_orders WHERE id=$1",ct,id) as string;
        var page = await stripe.PaidInvoices(subscription,previous,ct);
        var next = Cursor(page,previous);
        await using var db = await Open(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        foreach (var item in page.GetProperty("data").EnumerateArray())
        {
            var invoice = MarketplaceStripe.Text(item,"id") ?? throw new InvalidDataException("Invoice ID required.");
            await using var add = Sql(db,"""
                INSERT INTO market_inbox(event_id,order_id,invoice,subscription)
                SELECT 'invoice-'||$1::text,$2,$1,$3 WHERE NOT EXISTS(
                   SELECT 1 FROM market_payments WHERE invoice=$1 AND order_id=$2)
                ON CONFLICT DO NOTHING
                """,invoice,id,subscription);
            await add.ExecuteNonQueryAsync(ct);
        }
        await using var finish = Sql(db,"""
            UPDATE market_orders SET invoice_cursor=$2::text WHERE id=$1
            """,id,next);
        await finish.ExecuteNonQueryAsync(ct);
        if (next != null)
        {
            await using var more = Sql(db,"""
                INSERT INTO market_inbox(event_id,order_id) VALUES($1,$2)
                ""","order-"+Guid.NewGuid().ToString("N"),id);
            await more.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    // A bank payout can aggregate many transfers. Never turn a failed bank payout into a second transfer.
    public async Task SavePayouts(string seller,JsonElement response,CancellationToken ct)
    {
        await using var db = await Open(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        foreach (var item in response.GetProperty("data").EnumerateArray())
        {
            await using var record = Sql(db,"""
                WITH changed AS (
                  INSERT INTO market_payouts AS p(provider_id,seller,amount,currency,status,arrival,failure)
                  VALUES($1,$2,$3,$4,$5,$6,$7::text)
                  ON CONFLICT(provider_id) DO UPDATE SET status=excluded.status,arrival=excluded.arrival,
                    failure=excluded.failure,checked_at=now()
                    WHERE p.seller=excluded.seller AND p.currency=excluded.currency AND p.amount=excluded.amount
                      AND p.status IS DISTINCT FROM excluded.status
                  RETURNING provider_id,status)
                INSERT INTO market_audit(actor,action,reference)
                SELECT 'system','payout-'||status,provider_id FROM changed WHERE status IN ('failed','canceled')
                """,item.GetProperty("id").GetString(),seller,item.GetProperty("amount").GetInt64(),
                item.GetProperty("currency").GetString(),item.GetProperty("status").GetString(),
                DateTimeOffset.FromUnixTimeSeconds(item.GetProperty("arrival_date").GetInt64()),
                MarketplaceStripe.Text(item,"failure_code"));
            await record.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task<bool> Requeue(string actor,string eventId,CancellationToken ct) =>
        await Query("""
            WITH retry AS (
              UPDATE market_inbox SET retry_at=now(),attempts=0 WHERE event_id=$1 AND processed_at IS NULL
              AND attempts>=20 AND retry_at<=now() RETURNING event_id)
            INSERT INTO market_audit(actor,action,reference) SELECT $2,'retry-event',event_id FROM retry RETURNING seq
            """,ct,eventId,actor) is long;

    // Stripe retains idempotency keys for at least 24 hours. Leave a four-hour margin, including
    // for jobs that waited in the inbox. Beyond it, only an operator can correlate an existing ID.
    private async Task<string?> ReplayCreatorCheckout(Order order, MarketplaceStripe stripe, CancellationToken ct)
    {
        if (order.Terms.Creator == null || order.Terms.Offer.Recurring || await Query("""
            SELECT id FROM market_orders WHERE id=$1 AND NOT closed AND session_id IS NULL
              AND created_at<=now()-interval '5 minutes' AND created_at>now()-interval '20 hours'
              AND NOT EXISTS (SELECT FROM market_payments WHERE order_id=$1)
            """, ct, order.Id) == null) return null;

        // Rebuild exactly the frozen provider request, even after a repricing. Never expose its URL. Stripe refuses it when
        // the buyer has changed their email since, and leaves it to an operator.
        var response = await stripe.Checkout(order.Id, order.Terms, await BuyerEmailAsync(order.Buyer, order.Terms, ct), ct);
        return MarketplaceStripe.Text(response, "id") ?? throw new InvalidDataException("Missing recovered session ID.");
    }

    private async Task BindReplayedSession(Guid order, string session, CancellationToken ct)
    {
        if (await Query("""
            WITH mapped AS (
              UPDATE market_orders SET session_id=$2,inspect_at=now()+interval '1 hour'
              WHERE id=$1 AND NOT closed AND session_id IS NULL RETURNING id)
            INSERT INTO market_audit(actor,action,reference)
              SELECT 'system','confirm-session',id::text FROM mapped RETURNING seq
            """, ct, order, session) == null &&
            await Query("SELECT id FROM market_orders WHERE id=$1 AND session_id=$2", ct, order, session) == null)
            throw new InvalidDataException("Recovered checkout identity changed.");
    }

    public async Task<bool> RecoverCheckout(string actor, Guid orderId, string sessionId,
        MarketplaceStripe stripe, CancellationToken ct)
    {
        var order = await OrderAsync(orderId,ct);
        if (order == null || order.Session != null || order.Terms.Live != _policy.Live ||
            order.Terms.Installation != _policy.InstallationId) return false;
        await stripe.VerifyPlatform(ct);
        var session = await stripe.Session(sessionId,ct);
        if (MarketplaceStripe.Text(session,"id") != sessionId ||
            MarketplaceStripe.Text(session,"metadata","marketplace_order") != orderId.ToString("N") ||
            MarketplaceStripe.Text(session,"metadata","installation") != _policy.InstallationId) return false;
        return await Query("""
            WITH mapped AS (
              UPDATE market_orders SET session_id=$1,inspect_at=now() WHERE id=$2 AND session_id IS NULL
                AND NOT closed RETURNING id)
            INSERT INTO market_audit(actor,action,reference) SELECT $3,'confirm-session',id::text FROM mapped RETURNING seq
            """,ct,sessionId,orderId,actor) is long;
    }
}
