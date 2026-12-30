using System.Text.Json;
using Accounts.Application.Billing;
using Accounts.Domain.Commerce;
using Accounts.Infrastructure.Stripe;
using static Accounts.Infrastructure.Stripe.MarketplaceStripe;

namespace Accounts.Infrastructure.Commerce;

public sealed partial class MarketStore : IMarketEventRouter
{
    public async Task<bool> EnqueueAsync(StripeEventInfo e, CancellationToken ct)
    {
        if (e.MarketOrder == null && e.Charge == null && e.SubscriptionId == null) return false;
        if (e.MarketOrder != null && (e.Installation != _policy.InstallationId || e.Live != _policy.Live))
            return true;
        // The metadata is a routing hint only. Never adopt a subscription or grant access from the notification.
        var order = e.MarketOrder ?? (Guid?)await Query("""
            SELECT id FROM market_orders WHERE subscription=$1::text
            UNION SELECT order_id FROM market_payments WHERE charge=$2::text LIMIT 1
            """,ct,e.SubscriptionId,e.Charge);
        if (order is null)
        {
            // Charge-only reversals can beat the first receipt. Retain a correlation hint and
            // let workspace billing process its own events independently. Only a verified
            // payment can bind a hint to an order. Never trust a sender-provided account.
            if (e.Live == _policy.Live && e.Charge != null && (e.Type == "charge.refunded" ||
                e.Type.StartsWith("refund.", StringComparison.Ordinal) ||
                e.Type.StartsWith("charge.dispute.", StringComparison.Ordinal)))
                await Query("""
                    INSERT INTO market_inbox(event_id,charge) VALUES($1,$2)
                    ON CONFLICT DO NOTHING
                    """,ct,e.Id,e.Charge);
            return false;
        }
        if (e.Live != _policy.Live) return true;
        var invoice = e.Type == "invoice.paid" ? e.ObjectId : null;
        await Query("""
            INSERT INTO market_inbox(event_id,order_id,charge,subscription,invoice)
            VALUES($1,$2,$3::text,$4::text,$5::text) ON CONFLICT DO NOTHING
            """,ct,e.Id,order,e.Charge,e.SubscriptionId,invoice);
        return true;
    }

    private sealed record Work(string Event, Guid Order, string? Charge, string? Invoice);
    private async Task<Work?> Take(CancellationToken ct)
    {
        await using var db = await Open(ct);
        await using var cmd = Sql(db,"""
            WITH ready AS (
              SELECT i.event_id,coalesce(i.order_id,p.order_id) AS mapped
              FROM market_inbox i LEFT JOIN market_payments p ON i.order_id IS NULL AND p.charge=i.charge
              WHERE i.processed_at IS NULL AND i.retry_at<=now() AND i.attempts<20
                AND coalesce(i.order_id,p.order_id) IS NOT NULL
              ORDER BY i.retry_at LIMIT 1 FOR UPDATE OF i SKIP LOCKED)
            -- Three times after 3 minutes, then ever more slowly: 20 attempts outlast an outage of three days.
            UPDATE market_inbox i SET retry_at=now()+interval '3 minutes'*power(2,greatest(0,least(attempts,9)-2)),
              attempts=attempts+1,order_id=ready.mapped
            FROM ready WHERE i.event_id=ready.event_id
            RETURNING i.event_id,i.order_id,i.charge,i.invoice
            """);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new(r.GetString(0),r.GetGuid(1),r.IsDBNull(2)?null:r.GetString(2),r.IsDBNull(3)?null:r.GetString(3));
    }

    public async Task<bool> ProcessAsync(MarketplaceStripe stripe, CancellationToken ct)
    {
        var job = await Take(ct);
        if (job == null) return false;
        var order = await OrderAsync(job.Order,ct) ?? throw new InvalidDataException("Unmapped order.");
        var replay = order.Session == null && job.Event == "recover-creator-" + order.Id;
        if (order.Session == null && !replay || order.Terms.Live != _policy.Live || order.Terms.Installation != _policy.InstallationId)
            throw new InvalidDataException("Waiting for checkout mapping.");
        // Admission checks are local. Use the normal daily provider reconciliation for unchanged sessions.
        if ((job.Event == "close-listing-" + order.Id || job.Event == "retire-terms-" + order.Id) &&
            order.Terms.Creator != null &&
            (order.Closed || await ListingOpenAsync(order, ct)))
            return await FinishEvent(job.Event, ct);
        await stripe.VerifyPlatform(ct);
        if (replay)
        {
            var recovered = await ReplayCreatorCheckout(order, stripe, ct);
            if (recovered == null) return await FinishEvent(job.Event, ct);
            order = order with { Session = recovered };
        }
        if (order.Session == null) throw new InvalidDataException("Missing session ID.");
        var session = await stripe.Session(order.Session,ct);
        if (Text(session,"metadata","marketplace_order") != order.Id.ToString("N") ||
            Text(session,"metadata","installation") != _policy.InstallationId)
            throw new InvalidDataException("Checkout purpose mismatch.");
        if (Text(session,"id") != order.Session || Text(session,"mode") != (order.Terms.Offer.Recurring ? "subscription" : "payment"))
            throw new InvalidDataException("Checkout identity mismatch.");
        if (replay) await BindReplayedSession(order.Id, order.Session, ct);
        var closing = catalog?.FindProduct(order.Terms.Offer.Product)?.AcceptsSales == false ||
            order.Terms.Creator != null && !await ListingOpenAsync(order, ct);
        if (closing && Text(session, "status") == "open")
        {
            // If payment won this race, retry from a fresh session and honor the captured payment.
            session = await stripe.ExpireSession(order.Session, ct);
            if (Text(session, "id") != order.Session || Text(session, "status") != "expired")
                throw new InvalidDataException("Waiting for checkout expiry.");
        }
        if (Text(session,"status") == "expired")
            await CloseExpired(order.Id,order.Session,session,ct);
        else if (Text(session,"payment_status") == "paid")
        {
            if (order.Terms.Offer.Recurring)
            {
                var subscription = Text(session,"subscription") ?? throw new InvalidDataException();
                if (await Query("""
                    UPDATE market_orders SET subscription=$1 WHERE id=$2
                    AND (subscription IS NULL OR subscription=$1) RETURNING id
                    """,ct,subscription,order.Id) == null) throw new InvalidDataException();
                // A payment requiring manual reconciliation must not postpone ending renewals.
                var plan = await SubscriptionState(stripe, order.Id, subscription, closing, ct);
                if (job.Invoice is not null)
                    await ReconcileInvoice(stripe,order,subscription,job.Invoice,ct);
                else if (job.Charge is not null)
                    await Refresh(stripe,order,job.Charge,ct);
                else if (Text(session,"invoice") is { } first)
                    await ReconcileInvoice(stripe,order,subscription,first,ct);
                if (Text(plan,"latest_invoice") is { } latest && latest != job.Invoice && latest != Text(session,"invoice"))
                {
                    var renewal = await stripe.Invoice(latest,ct);
                    if (Text(renewal,"status") == "paid")
                        await ReconcileInvoice(stripe,order,subscription,latest,ct,renewal);
                }
                if (job.Event.StartsWith("order-",StringComparison.Ordinal))
                    await ScheduleInvoices(stripe,order.Id,subscription,ct);
                if (Text(plan,"status") is "canceled" or "incomplete_expired")
                    await Query("""
                        WITH ending AS (UPDATE market_orders SET closed=true WHERE id=$1 AND NOT closed RETURNING id)
                        INSERT INTO market_inbox(event_id,order_id)
                        SELECT 'order-end-'||id::text,id FROM ending ON CONFLICT DO NOTHING
                        """,ct,order.Id);
            }
            else
            {
                var intent = await stripe.Intent(Text(session,"payment_intent") ?? throw new InvalidDataException(),ct);
                var charge = Text(intent,"latest_charge") ?? throw new InvalidDataException();
                var tax = session.GetProperty("total_details").GetProperty("amount_tax").GetInt64();
                var paid = await stripe.Charge(charge,tax,null,null,ct);
                await Apply(order,paid with
                {
                    TaxRegion = tax > 0 ? MarketplaceStripe.TaxRegion(session) : null,
                    BuyerCountry = Text(session,"customer_details","address","country")
                },ct);
            }
        }
        else if (Text(session,"status") == "complete" && order.Terms.Offer.Recurring &&
            Text(session,"subscription") is { } unpaidSubscription)
        {
            var plan = await SubscriptionState(stripe, order.Id, unpaidSubscription, closing, ct);
            if (Text(plan,"status") is "canceled" or "incomplete_expired")
                await Query("UPDATE market_orders SET closed=true WHERE id=$1",ct,order.Id);
            else if (job.Invoice != null) throw new InvalidDataException("Waiting for checkout confirmation.");
        }
        else if (job.Invoice != null) throw new InvalidDataException("Waiting for checkout confirmation.");
        else if (Text(session,"status")=="complete" && Text(session,"payment_intent") is { } pi)
        {
            var intent = await stripe.Intent(pi,ct);
            if (Text(intent,"status") is "canceled" or "requires_payment_method")
                await Query("UPDATE market_orders SET closed=true WHERE id=$1",ct,order.Id);
        }
        return await FinishEvent(job.Event, ct);
    }

    // Expiry is authoritative only for this exact, still-unpaid provider session.
    // A delayed or conflicting signal must never free a paid order for repurchase.
    private async Task CloseExpired(Guid id, string sessionId, JsonElement session, CancellationToken ct)
    {
        if (Text(session,"id") != sessionId || Text(session,"metadata","marketplace_order") != id.ToString("N") ||
            Text(session,"metadata","installation") != _policy.InstallationId || Text(session,"status") != "expired" ||
            Text(session,"payment_status") != "unpaid")
            throw new InvalidDataException("No confirmed unpaid checkout expiry.");
        if (await Query("""
            UPDATE market_orders SET closed=true WHERE id=$1 AND session_id=$2
            AND NOT EXISTS (SELECT FROM market_payments WHERE order_id=$1) RETURNING id
            """,ct,id,sessionId) == null)
            throw new InvalidDataException("Checkout settlement changed during expiry.");
    }

    private async Task<bool> FinishEvent(string id, CancellationToken ct)
    {
        await Query("UPDATE market_inbox SET processed_at=now() WHERE event_id=$1",ct,id);
        return true;
    }

    private async Task<JsonElement> SubscriptionState(MarketplaceStripe stripe, Guid order, string subscription,
        bool closing, CancellationToken ct)
    {
        static bool Ending(JsonElement state) =>
            state.TryGetProperty("cancel_at_period_end", out var ending) && ending.ValueKind == JsonValueKind.True;

        var plan = await stripe.Subscription(subscription, ct);
        if (Text(plan, "id") != subscription || Text(plan, "metadata", "installation") != _policy.InstallationId ||
            Text(plan, "metadata", "marketplace_order") != order.ToString("N"))
            throw new InvalidDataException("Subscription identity mismatch.");
        if (closing && Text(plan, "status") is "active" or "trialing" or "past_due" && !Ending(plan))
        {
            var canceled = await stripe.Cancel(subscription, ct);
            if (Text(canceled, "id") != subscription || !Ending(canceled))
                throw new InvalidDataException("Provider did not confirm period-end cancellation.");
        }
        return plan;
    }

    private async Task ReconcileInvoice(MarketplaceStripe stripe,Order order,string subscription,string id,
        CancellationToken ct, JsonElement? fetched = null)
    {
        var invoice = fetched ?? await stripe.Invoice(id,ct);
        if (Text(invoice,"parent","subscription_details","subscription") != subscription ||
            Text(invoice,"status") != "paid") throw new InvalidDataException("Invoice identity mismatch.");
        // Creator subscriptions have a single recurring product. Mixed payment methods require operator review.
        var payment = invoice.GetProperty("payments").GetProperty("data").EnumerateArray().Single(p=>Text(p,"status")=="paid");
        var intent = payment.GetProperty("payment").GetProperty("payment_intent");
        if (intent.ValueKind == JsonValueKind.String)
            intent = await stripe.Intent(intent.GetString()!,ct);
        var charge = Text(intent,"latest_charge") ?? throw new InvalidDataException();
        var line = invoice.GetProperty("lines").GetProperty("data").EnumerateArray().Single();
        var end = DateTimeOffset.FromUnixTimeSeconds(line.GetProperty("period").GetProperty("end").GetInt64());
        long tax = invoice.GetProperty("total_taxes").EnumerateArray().Sum(t=>t.GetProperty("amount").GetInt64());
        await Apply(order,await stripe.Charge(charge,tax,end,id,ct),ct);
    }

    private async Task<ChargeState> Refresh(MarketplaceStripe stripe, Order order,string charge,CancellationToken ct)
    {
        long tax;
        DateTimeOffset? end;
        await using (var db = await Open(ct))
        {
            await using var cmd = Sql(db,"SELECT tax,valid_until FROM market_payments WHERE charge=$1 AND order_id=$2",
                charge,order.Id);
            await using var row = await cmd.ExecuteReaderAsync(ct);
            if (!await row.ReadAsync(ct)) throw new InvalidDataException("Pending charge correlation.");
            tax = row.GetInt64(0);
            end = row.IsDBNull(1) ? null : row.GetFieldValue<DateTimeOffset>(1);
        }
        var current = await stripe.Charge(charge,tax,end,null,ct);
        await Apply(order,current,ct);
        return current;
    }

    private async Task Apply(Order order,ChargeState c,CancellationToken ct, DisputeDecision? decision = null)
    {
        var terms = order.Terms;
        if (c.Amount-c.Tax != terms.Offer.Amount || c.Currency != terms.Offer.Currency ||
            terms.Offer.Recurring != c.End.HasValue) throw new InvalidDataException("Charge differs from saved terms.");
        await using var db = await Open(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        var remedy = terms.Creator == null ? null : await ReviewedRemedy(db, c, decision, ct);
        var a = Allocation.Calculate(c.Amount,c.Tax,remedy ?? c.Refund,remedy.HasValue ? 0 : c.Disputed,
            new FeeSchedule(terms.Fee.BasisPoints,terms.Fee.Minimum));
        // The creator program settles USD in USD. Use the actual fee on the original balance
        // transaction. Charge it once, capped at positive proceeds. A fully refunded order
        // leaves any non-returned provider cost with the operator.
        long recovery = 0;
        if (terms.Creator is { } creator)
        {
            if (c.Currency != "usd" || c.BalanceCurrency != "usd" || c.BalanceAmount != c.Amount ||
                c.ProcessingFee < 0 || c.ProcessingFee > c.Amount || creator.Policy.BasisPoints != terms.Fee.BasisPoints ||
                creator.Policy.RefundDays != terms.RefundDays)
                throw new InvalidDataException("Unverified creator charge or settlement currency.");
            recovery = Math.Min(a.Creator,c.ProcessingFee);
            a = a with { Creator = a.Creator-recovery };
        }
        var grant = a.BuyerNet>0 && !c.Pending && c.Disputed==0 && terms.Offer.Kind!="tip";
        var review = a.Review || (c.Disputed > 0 && !c.Pending && a.BuyerNet > 0);
        if (c.BalanceId == null || c.BalanceCurrency == null || c.BalanceAmount <= 0)
            throw new InvalidDataException("Charge needs a balance transaction.");
        // Creation can precede capture by days. Start both creator windows on first verified
        // success and never reset them on a webhook replay or a later balance adjustment.
        var paidAt = terms.Creator == null ? c.PaidAt : DateTimeOffset.UtcNow;
        var fullRefund = !c.Pending && c.Disputed == 0 && c.Refund == c.Amount;
        if (fullRefund)
        {
            // The original refund dispatch could have lost its response before clearing
            // a duplicate-sale or delivery hold. Leave independent recovery and payout holds alone.
            await using var resolved = Sql(db, """
                UPDATE market_payments SET hold=NULL
                WHERE charge=$1 AND refund_uncertain AND hold IN ('overlap','delivery')
                """, c.Id);
            await resolved.ExecuteNonQueryAsync(ct);
        }
        await using var cmd = Sql(db,"""
            INSERT INTO market_payments AS p
            (charge,order_id,currency,gross,tax,refunded,disputed,payable,paid_at,valid_until,release_at,review,entitled,
                pending,balance_id,balance_currency,balance_amount,processing_fee,exchange_rate,observed_at,invoice,review_since,remedy_evidence,tax_region,dispute_due)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10::timestamptz,$11,$12,$13,$14,$15,$16,$17,$18,$19::numeric,$20,$21::text,
                CASE WHEN $12 THEN now() END,$24::text,$25::text,$26::timestamptz)
            ON CONFLICT(charge) DO UPDATE SET refunded=excluded.refunded,disputed=excluded.disputed,payable=excluded.payable,
              -- An operator's release stands while the refunded and disputed amounts it was made for do.
              remedy_total=$23::bigint,remedy_evidence=excluded.remedy_evidence,
              released=p.released AND p.refunded=excluded.refunded AND p.disputed=excluded.disputed
                AND p.remedy_total IS NOT DISTINCT FROM $23::bigint AND p.remedy_evidence IS NOT DISTINCT FROM excluded.remedy_evidence,
              refund_requested_at=CASE WHEN greatest(excluded.refunded,excluded.disputed,$23::bigint)<excluded.gross OR excluded.pending THEN p.refund_requested_at END,
              guaranteed_refund=p.guaranteed_refund AND (greatest(excluded.refunded,excluded.disputed,$23::bigint)<excluded.gross OR excluded.pending),
              review=p.hold IS NOT NULL OR (p.refund_requested_at IS NOT NULL AND
                  (greatest(excluded.refunded,excluded.disputed,$23::bigint)<excluded.gross OR excluded.pending)) OR (excluded.review AND NOT
                (p.released AND p.refunded=excluded.refunded AND p.disputed=excluded.disputed AND p.remedy_total IS NOT DISTINCT FROM $23::bigint AND p.remedy_evidence IS NOT DISTINCT FROM excluded.remedy_evidence)),
              review_since=CASE WHEN p.hold IS NOT NULL OR (p.refund_requested_at IS NOT NULL AND
                  (greatest(excluded.refunded,excluded.disputed,$23::bigint)<excluded.gross OR excluded.pending)) OR (excluded.review AND NOT
                (p.released AND p.refunded=excluded.refunded AND p.disputed=excluded.disputed AND p.remedy_total IS NOT DISTINCT FROM $23::bigint AND p.remedy_evidence IS NOT DISTINCT FROM excluded.remedy_evidence))
                THEN coalesce(p.review_since,now()) END,
              -- If a lost reply is followed by an unchanged charge, the operator can
              -- retry only after this read, using the original Stripe idempotency key.
              revision=CASE WHEN p.refund_uncertain AND NOT excluded.pending AND p.refunded=excluded.refunded
                AND p.disputed=excluded.disputed AND p.payable=excluded.payable THEN p.revision ELSE p.revision+1 END,
              entitled=excluded.entitled,pending=excluded.pending,refund_uncertain=p.refund_uncertain AND excluded.pending,
              checked_at=now(),observed_at=excluded.observed_at,invoice=coalesce(p.invoice,excluded.invoice),
              tax_region=coalesce(p.tax_region,excluded.tax_region),dispute_due=excluded.dispute_due
            WHERE p.order_id=excluded.order_id AND p.observed_at<=excluded.observed_at
              AND p.balance_id=excluded.balance_id AND p.balance_amount=excluded.balance_amount
              AND p.balance_currency=excluded.balance_currency AND p.gross=excluded.gross
              AND ($22=false OR p.processing_fee=excluded.processing_fee)
            RETURNING revision,review,refund_notice
            """,c.Id,order.Id,c.Currency,c.Amount,c.Tax,c.Refund,c.Disputed,a.Creator,paidAt,c.End,
            paidAt.AddDays(terms.Creator?.Policy.HoldDays ?? terms.RefundDays),review,grant,c.Pending,c.BalanceId,c.BalanceCurrency,
            c.BalanceAmount,c.ProcessingFee,c.ExchangeRate,c.ObservedAt,c.Invoice,terms.Creator != null,remedy,terms.Creator == null ? null : c.RemedyEvidence,
            c.TaxRegion,c.DisputeDue);
        int rev;
        string? notice;
        await using (var saved = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await saved.ReadAsync(ct)) throw new InvalidDataException("Inconsistent charge snapshot.");
            rev = saved.GetInt32(0);
            review = saved.GetBoolean(1);
            notice = saved.IsDBNull(2) ? null : saved.GetString(2);
        }
        if (terms.Creator != null && (c.Pending || a.BuyerNet > 0))
        {
            // The original request is immutable. A later failed provider remedy must restore
            // the hold in this same transaction, even after the original window expired.
            await using var reopen = Sql(db, """
                WITH restored AS (
                  UPDATE market_payments p SET refund_requested_at=a.created_at,review=true,released=false,
                    review_since=coalesce(p.review_since,now()),
                    guaranteed_refund=a.created_at<=p.paid_at+make_interval(days=>$2)
                  FROM market_audit a
                  WHERE p.charge=$1 AND a.action='refund-request' AND a.reference=p.charge
                    AND p.refund_requested_at IS NULL
                    AND NOT EXISTS(SELECT FROM market_audit r WHERE r.action='resolve-refund'
                        AND r.reference=p.charge AND r.created_at>=a.created_at)
                  RETURNING p.charge)
                INSERT INTO market_audit(actor,action,reference,note)
                  SELECT 'system','refund-reopened',charge,'Recheck provider outcome' FROM restored
                """,c.Id,terms.RefundDays);
            if (await reopen.ExecuteNonQueryAsync(ct) != 0) review = true;
        }
        // The upsert holds the charge lock. A combined remedy, a chargeback or a
        // pending adjustment is never proof that Stripe refunded the full amount.
        var confirmed = notice == null && fullRefund;
        var reversed = notice == "confirmed" && !c.Pending && c.Refund < c.Amount;
        if (confirmed || reversed)
        {
            var transition = reversed ? "corrected" : "confirmed";
            // Refunds issued without a buyer filing need a durable review hold too.
            await using var mark = Sql(db, """
                UPDATE market_payments SET refund_notice=$2,
                  hold=CASE WHEN $3 AND refund_requested_at IS NULL THEN coalesce(hold,'recovery') ELSE hold END,
                  review=review OR $3,released=released AND NOT $3,
                  review_since=CASE WHEN $3 THEN coalesce(review_since,now()) ELSE review_since END
                WHERE charge=$1
                """, c.Id, transition, reversed);
            await mark.ExecuteNonQueryAsync(ct);
            review |= reversed;
            await notices.QueueRefundAsync(db, order, c.Id, transition, ct);
        }
        await using var post = Sql(db,"""
            INSERT INTO market_journal(reference,charge,currency,cash,seller,operator_fee,taxes,processor_recovery)
            SELECT $1,$2,$3,$4-coalesce(sum(cash),0),-$5-coalesce(sum(seller),0),
              -$6-coalesce(sum(operator_fee),0),-$7-coalesce(sum(taxes),0),-$8-coalesce(sum(processor_recovery),0)
            FROM market_journal WHERE charge=$2 AND reference LIKE 'state:%'
            HAVING $4<>coalesce(sum(cash),0) OR -$5<>coalesce(sum(seller),0)
              OR -$6<>coalesce(sum(operator_fee),0) OR -$7<>coalesce(sum(taxes),0) OR -$8<>coalesce(sum(processor_recovery),0)
            ""","state:"+c.Id+":"+rev,c.Id,c.Currency,a.BuyerNet,a.Creator,a.OperatorFee,a.Tax,recovery);
        await post.ExecuteNonQueryAsync(ct);
        await using var balance = Sql(db,"""
            INSERT INTO market_balances(reference,charge,currency,cash,creator,fees,proceeds)
            VALUES($1,$2,$3,$4-$5,0,$5,-$4) ON CONFLICT(reference) DO NOTHING
            """,c.BalanceId,c.Id,c.BalanceCurrency,c.BalanceAmount,c.ProcessingFee);
        await balance.ExecuteNonQueryAsync(ct);
        foreach (var item in c.Adjustments ?? [])
        {
            await using var delta = Sql(db,"""
                INSERT INTO market_balances(reference,charge,currency,cash,creator,fees,proceeds,exchange_rate)
                VALUES($1,$2,$3,$4-$5,0,$5,-$4,$6::numeric) ON CONFLICT(reference) DO NOTHING
                """,item.Id,c.Id,item.Currency,item.Amount,item.Fee,item.ExchangeRate);
            await delta.ExecuteNonQueryAsync(ct);
        }
        if (terms.Offer.Kind == "sale" && a.BuyerNet == 0 && !c.Pending && !review)
        {
            await using var close = Sql(db,"UPDATE market_orders SET closed=true WHERE id=$1",order.Id);
            await close.ExecuteNonQueryAsync(ct);
        }
        if (grant)
        {
            // A failed refund can restore an earlier right after a replacement checkout has started.
            // Keep the buyer's access and hold both payouts until an operator refunds or releases them.
            await using var overlap = Sql(db,"""
                WITH conflicts AS (
                  SELECT old.id AS a, other.id AS b FROM market_orders old
                  JOIN market_orders other ON other.buyer=old.buyer AND other.product=old.product AND other.resource=old.resource
                  WHERE old.id=$1 AND old.id<>other.id AND old.kind<>'tip' AND other.kind<>'tip'
                    AND EXISTS(SELECT 1 FROM market_payments x WHERE x.order_id=old.id AND x.entitled
                              AND (x.valid_until IS NULL OR x.valid_until>now()))
                    AND (NOT other.closed OR EXISTS(SELECT 1 FROM market_payments y WHERE y.order_id=other.id
                              AND y.entitled AND (y.valid_until IS NULL OR y.valid_until>now())))),
                held AS (
                  UPDATE market_payments SET review=true,hold='overlap',review_since=now() WHERE NOT review AND NOT released AND
                    order_id IN (SELECT a FROM conflicts UNION SELECT b FROM conflicts)
                  RETURNING charge)
                INSERT INTO market_audit(actor,action,reference,note)
                  SELECT 'system','review-recovery',charge,'overlap' FROM held
                """,order.Id);
            await overlap.ExecuteNonQueryAsync(ct);
        }
        if (terms.Creator?.BuyerCountry is { } said && c.BuyerCountry is { } country && country != said && a.BuyerNet > 0)
        {
            // Not one of the countries we sell in, whatever the buyer confirmed. An operator refunds or releases it.
            await using var abroad = Sql(db,"""
                WITH held AS (
                  UPDATE market_payments SET review=true,hold='country',review_since=now()
                  WHERE charge=$1 AND NOT review AND NOT released RETURNING charge)
                INSERT INTO market_audit(actor,action,reference,note)
                  SELECT 'system','review-recovery',charge,'country' FROM held
                """,c.Id);
            await abroad.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }
}
