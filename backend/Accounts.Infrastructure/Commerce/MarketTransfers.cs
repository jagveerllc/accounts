using System.Text.Json;
using Accounts.Application.Billing;
using Accounts.Domain.Commerce;
using Accounts.Infrastructure.Stripe;
using Npgsql;

namespace Accounts.Infrastructure.Commerce;

public sealed partial class MarketStore
{
    /// <param name="Fresh">Claimed just now, so no earlier attempt can have reached Stripe.</param>
    private sealed record Move(Guid Id, string Charge, long Amount, string? Reverse, string Currency, long Settlement,
        bool FromBalance, bool Fresh = false);

    private async Task<Move?> ClaimMove(string charge, ChargeState state, bool eligible, string? verifiedTransfer, CancellationToken ct)
    {
        await using var db = await Open(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        long outstanding;
        bool released;
        long writtenOff;
        await using (var cmd = Sql(db,"""
            SELECT payable-transferred-written_off,released,written_off FROM market_payments
            WHERE charge=$1 AND refunded=$2 AND disputed=$3 AND NOT review AND NOT pending
              AND (payable<transferred+written_off OR written_off<0 OR (release_at<=now() AND (disputed=0 OR released) AND $4))
            FOR UPDATE
            """,charge,state.Refund,state.Disputed,eligible))
        await using (var due = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await due.ReadAsync(ct) || due.GetInt64(0) == 0) return null;
            outstanding = due.GetInt64(0);
            released = due.GetBoolean(1);
            writtenOff = due.GetInt64(2);
        }

        if (state.BalanceCurrency is null || state.BalanceAmount <= 0) return null;
        // Rounding and reviewed loss decisions are reversible. Undo it before trying to move
        // money Stripe never sent, or paying twice after a dispute is won.
        if (writtenOff != 0 && Math.Sign(writtenOff) != Math.Sign(outstanding))
        {
            var unwind = Math.Sign(outstanding) * Math.Min(Math.Abs(outstanding), Math.Abs(writtenOff));
            await WriteOff(db,charge,unwind,ct,unwind: true);
            outstanding -= unwind;
            // Undoing a loss is bookkeeping, never authority for a new payout.
            if (outstanding == 0 || outstanding > 0 && !eligible)
            {
                await tx.CommitAsync(ct);
                return null;
            }
        }
        if (outstanding > 0 && !eligible) return null;
        var settlement = BalanceConversion.Prorate(Math.Abs(outstanding),state.Amount,state.BalanceAmount);
        string? reverse = null, hold = null;
        var fromBalance = false;
        if (outstanding < 0)
        {
            if (verifiedTransfer == null)
            {
                await Hold(db,charge,"recovery","No verified transfer to reverse",ct);
                await tx.CommitAsync(ct);
                return null;
            }
            await using var target = Sql(db,"""
                SELECT provider_id,amount-reversed,settlement-settlement_reversed FROM market_moves WHERE charge=$1 AND provider_id IS NOT NULL
                AND amount>reversed ORDER BY created_at DESC,id LIMIT 1 FOR UPDATE
                """,charge);
            await using var r = await target.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            reverse = r.GetString(0);
            // A concurrent worker may have settled this transfer since provider verification.
            if (reverse != verifiedTransfer) return null;
            outstanding = -Math.Min(-outstanding,r.GetInt64(1));
            settlement = r.IsDBNull(2) || r.GetInt64(2) <= 0 ? 0 :
                -BalanceConversion.Prorate(-outstanding, r.GetInt64(1), r.GetInt64(2));
        }
        else
        {
            // Stripe's source charge limit is cumulative. Reversals do not authorize reusing it, so sending the share
            // again would come from the operator's own balance: an operator decides that.
            await using var prior = Sql(db,"""
                SELECT EXISTS(SELECT FROM market_moves WHERE charge=$1 AND provider_id IS NOT NULL AND amount<0)
                """,charge);
            fromBalance = await prior.ExecuteScalarAsync(ct) is true;
            if (fromBalance && !released) hold = "recovery";
        }
        if (settlement == 0 && hold == null)
        {
            // Less than one minor unit of the settlement currency, which Stripe can't move. Released: let it go.
            if (released)
                await WriteOff(db,charge,outstanding,ct);
            else
                hold = "rounding";
        }
        if (hold != null) await Hold(db,charge,hold,null,ct);
        if (hold != null || settlement == 0)
        {
            await tx.CommitAsync(ct);
            return null;
        }
        // Persist the request before dispatch. After the safe idempotency window never guess or issue a fresh transfer.
        var id = Guid.NewGuid();
        await using var claim = Sql(db,"""
            INSERT INTO market_moves AS m(id,charge,transfer_ref,amount,retry_at,currency,settlement,from_balance)
            VALUES($1,$2,$3::text,$4,now()+interval '5 minutes',$5,$6,$7)
            ON CONFLICT(charge) WHERE provider_id IS NULL DO UPDATE
            SET retry_at=excluded.retry_at
            WHERE m.created_at>now()-interval '20 hours' AND m.retry_at<=now()
              AND m.currency=excluded.currency AND m.settlement=excluded.settlement
              AND m.amount=excluded.amount AND m.from_balance=excluded.from_balance AND m.transfer_ref IS NOT DISTINCT FROM excluded.transfer_ref AND NOT m.review
            RETURNING id
            """,id,charge,reverse,outstanding,state.BalanceCurrency,settlement,fromBalance);
        if (await claim.ExecuteScalarAsync(ct) is not Guid operation) return null;
        await tx.CommitAsync(ct);
        return new(operation,charge,outstanding,reverse,state.BalanceCurrency,settlement,fromBalance,operation == id);
    }

    /// <summary>Stops a payment's transfers until an operator decides (<see cref="ReleasePayment"/>, <see cref="RefundPayment"/>).</summary>
    private static async Task Hold(NpgsqlConnection db,string charge,string reason,string? detail,CancellationToken ct)
    {
        await using var hold = Sql(db,"""
            WITH paused AS (
              UPDATE market_payments SET review=true,hold=$2,released=false,review_since=now()
              WHERE charge=$1 AND NOT review RETURNING charge)
            INSERT INTO market_audit(actor,action,reference,note) SELECT 'system','review-recovery',charge,$3 FROM paused
            """,charge,reason,detail == null ? reason : reason + ": " + detail);
        await hold.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Books what can't be moved to the operator, so the payment is settled and its journal still balances.</summary>
    private static async Task WriteOff(NpgsqlConnection db,string charge,long amount,CancellationToken ct,bool unwind = false)
    {
        await using var write = Sql(db,"""
            WITH settled AS (
              UPDATE market_payments SET written_off=written_off+$2 WHERE charge=$1 RETURNING charge,currency,revision),
            entry AS (
              INSERT INTO market_journal(reference,charge,currency,cash,seller,operator_fee,taxes)
              SELECT $3||charge||':'||revision,charge,currency,0,$2,-$2,0 FROM settled)
            INSERT INTO market_audit(actor,action,reference,note)
              SELECT 'system',$4,charge,$2::text||' '||currency FROM settled
            """,charge,amount,unwind ? "writeoff:undo:" : "writeoff:",unwind ? "undo-write-off" : "write-off");
        await write.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Stripe refused a movement on its first attempt, so it doesn't exist: forget it and hold the payment. Releasing the
    /// payment tries again as a new movement (the same one would only repeat Stripe's refusal). A share that the operator's
    /// own Stripe balance didn't cover needs no decision: it is tried again until the money is there.
    /// </summary>
    private async Task Refuse(Move move,string? reason,CancellationToken ct)
    {
        await using var db = await Open(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await using var forget = Sql(db,"DELETE FROM market_moves WHERE id=$1 AND provider_id IS NULL",move.Id);
        var forgotten = await forget.ExecuteNonQueryAsync(ct) == 1;
        if (forgotten && move.Reverse == null && reason == "balance_insufficient")
        {
            await using var later = Sql(db,"""
                UPDATE market_payments SET balance_short=true,retry_at=now()+interval '3 hours' WHERE charge=$1
                """,move.Charge);
            await later.ExecuteNonQueryAsync(ct);
        }
        else if (forgotten)
        {
            await Hold(db,move.Charge,"refused",reason,ct);
            if (move.Fresh && move.Reverse != null && reason == "balance_insufficient")
            {
                // Only a first-attempt balance shortfall qualifies. Lookup misses, already-reversed
                // transfers and generic rejections need provider reconciliation, not a write-off.
                await using var record = Sql(db,"""
                    INSERT INTO market_audit(actor,action,reference,note)
                    SELECT 'system','reversal-refused',charge,$2::text FROM market_payments
                    WHERE charge=$1 AND review AND hold='refused'
                    """,move.Charge,move.Amount);
                await record.ExecuteNonQueryAsync(ct);
            }
        }
        await tx.CommitAsync(ct);
    }

    // Reversals use the original order and original Stripe movement even if the seller
    // has closed their account. Do not trust a re-enrollment or hold a lock during I/O.
    private async Task<string?> VerifySource(MarketplaceStripe stripe,string charge,string seller,CancellationToken ct)
    {
        Move source;
        string reference;
        await using (var db = await Open(ct))
        await using (var cmd = Sql(db,"""
            SELECT id,provider_id,amount,currency,settlement,from_balance FROM market_moves
            WHERE charge=$1 AND provider_id IS NOT NULL AND amount>reversed
            ORDER BY created_at DESC,id LIMIT 1
            """,charge))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            // A rounding write-off can be undone without a provider operation.
            if (!await r.ReadAsync(ct)) return null;
            reference = r.GetString(1);
            source = new(r.GetGuid(0),charge,r.GetInt64(2),null,r.GetString(3),r.GetInt64(4),r.GetBoolean(5));
        }
        await stripe.VerifyMovement(source.Id,reference,null,seller,charge,source.FromBalance,
            source.Settlement,source.Currency,ct);
        return reference;
    }

    public async Task<bool> SettleAsync(MarketplaceStripe stripe, CancellationToken ct)
    {
        if (!_policy.ReleaseTransfers) return false;
        // Qualify mature USD balances together. Moving the first charge must not strand the
        // rest of the same group below the threshold. Qualification does not bypass holds or
        // any subsequent seller, refund, dispute or transfer checks. What a creator owes back, because their Stripe
        // balance was empty, has to be covered too: smaller shares would go to their bank, and the debt would stay.
        await Query($"""
            WITH eligible AS MATERIALIZED (
              SELECT p.charge,o.seller,p.payable-p.transferred-p.written_off AS amount,
                (o.terms->'creator'->'policy'->>'payoutCents')::bigint AS minimum
              FROM market_payments p JOIN market_orders o ON o.id=p.order_id
              WHERE o.terms ? 'creator' AND p.currency='usd' AND p.payout_qualified_at IS NULL AND
                NOT p.review AND NOT p.pending AND (p.disputed=0 OR p.released) AND p.release_at<=now() AND
                p.payable>p.transferred+p.written_off
              ORDER BY p.charge FOR UPDATE OF p
            ), totals AS (SELECT seller,sum(amount) AS available FROM eligible GROUP BY seller),
            debts AS (
              SELECT o.seller,sum(p.transferred+p.written_off-p.payable) AS owed
              FROM market_payments p JOIN market_orders o ON o.id=p.order_id
              WHERE p.currency='usd' AND {Refused}
              GROUP BY o.seller)
            UPDATE market_payments p SET payout_qualified_at=now()
            FROM eligible e JOIN totals t USING(seller) LEFT JOIN debts d USING(seller)
            WHERE p.charge=e.charge AND t.available>=greatest(e.minimum,d.owed)
            """,ct);
        Guid orderId;
        string charge;
        bool recovery;
        await using (var db = await Open(ct))
        await using (var cmd = Sql(db,"""
            UPDATE market_payments SET retry_at=now()+interval '1 hour' WHERE charge=(
                SELECT charge FROM market_payments p WHERE NOT review AND NOT pending AND retry_at <=now()
                  AND NOT EXISTS (SELECT FROM market_moves m WHERE m.charge=p.charge
                    AND m.provider_id IS NULL AND (m.review OR m.retry_at>now() OR m.created_at<=now()-interval '20 hours')) AND
                  (payable<transferred+written_off OR (written_off<0 AND payable>transferred+written_off) OR
                    (payable>transferred+written_off AND release_at<=now() AND (disputed=0 OR released)
                      AND (p.payout_qualified_at IS NOT NULL OR NOT EXISTS (
                        SELECT FROM market_orders o WHERE o.id=p.order_id AND o.terms ? 'creator'))))
                ORDER BY retry_at LIMIT 1 FOR UPDATE SKIP LOCKED)
            RETURNING charge,order_id,payable<transferred+written_off OR written_off<0
            """))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) return false;
            charge = r.GetString(0);
            orderId = r.GetGuid(1);
            recovery = r.GetBoolean(2);
        }
        var order = await OrderAsync(orderId,ct) ?? throw new InvalidDataException();
        var t = order.Terms;
        if (t.Installation != _policy.InstallationId || t.Live != _policy.Live) throw new InvalidDataException();
        var local = recovery ? null : await SellerAsync(t.Offer.CreatorSub,ct);
        if (!recovery && (local == null || local.OwnerId != order.Seller || local.StripeId != t.CreatorAccount))
        {
            await using var db = await Open(ct);
            await Hold(db,charge,"recovery","Creator account unavailable",ct);
            return true;
        }
        await stripe.VerifyPlatform(ct);
        var delay = t.Creator?.Policy.HoldDays ?? t.RefundDays;
        var eligible = _policy.ReleaseTransfers && local is { Suspended: false } &&
            local.StripeId == t.CreatorAccount && local.OwnerId == order.Seller &&
            _policy.Permits(t.Country,t.Offer.Currency,delay) &&
            _policy.Routes.Any(route => route.CreatorCountry == t.Country && route.Currency == t.Offer.Currency &&
                route.SettlementCurrency == t.BankCurrency);
        if (eligible)
        {
            var seller = await stripe.SellerState(t.CreatorAccount,ct);
            eligible = seller.Eligible(_policy,t.Country,t.Offer.Currency,delay);
        }
        var snapshot = await Refresh(stripe,order,charge,ct);
        string? source = null;
        if (recovery && !snapshot.Pending)
        {
            try { source = await VerifySource(stripe,charge,t.CreatorAccount,ct); }
            catch (InvalidDataException)
            {
                await using var db = await Open(ct);
                await Hold(db,charge,"recovery","Original transfer did not match the order",ct);
                return true;
            }
        }
        var move = await ClaimMove(charge,snapshot,eligible && !snapshot.Pending,source,ct);
        if (move == null) return true;
        string reference;
        try
        {
            reference = await stripe.Move(move.Id,charge,t.CreatorAccount,move.Currency,move.Settlement,move.Reverse,
                move.FromBalance,ct);
        }
        catch (BillingProviderException ex) when (ex.Refused && move.Fresh)
        {
            await Refuse(move,ex.Code,ct);
            return true;
        }
        await Complete(move,reference,ct);
        return true;
    }

    private async Task Complete(Move m,string reference,CancellationToken ct, string? operatorId = null)
    {
        await using var db = await Open(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await using var payment = Sql(db,"""
            UPDATE market_payments SET transferred=transferred+$2,retry_at=now(),balance_short=false
            WHERE charge=$1 RETURNING currency
            """,m.Charge,m.Amount);
        var currency = (string?)await payment.ExecuteScalarAsync(ct) ?? throw new InvalidDataException();
        await using var move = Sql(db,"""
            UPDATE market_moves SET provider_id=$2, review=false WHERE id=$1 AND provider_id IS NULL RETURNING id
            """,m.Id,reference);
        if (await move.ExecuteScalarAsync(ct) is null) return; // concurrent duplicate, roll back
        if (m.Reverse != null)
        {
            await using var reversal = Sql(db,"""
                UPDATE market_moves SET reversed=reversed-$2,settlement_reversed=settlement_reversed-$3
                WHERE provider_id=$1 AND amount-reversed>=-$2 AND settlement-settlement_reversed>=-$3 AND charge=$4
                """,m.Reverse,m.Amount,m.Settlement,m.Charge);
            if (await reversal.ExecuteNonQueryAsync(ct)!=1) throw new InvalidDataException();
        }
        await using var entry = Sql(db,"""
            INSERT INTO market_journal(reference,charge,currency,cash,seller,operator_fee,taxes)
            VALUES($1,$2,$3,-$4,$4,0,0)
            ""","move:"+reference,m.Charge,currency,m.Amount);
        await entry.ExecuteNonQueryAsync(ct);
        await using var settled = Sql(db,"""
            INSERT INTO market_balances(reference,charge,currency,cash,creator,fees,proceeds)
            VALUES($1,$2,$3,-$4,$4,0,0)
            ""","move:"+reference,m.Charge,m.Currency,m.Settlement);
        await settled.ExecuteNonQueryAsync(ct);
        if (operatorId != null)
        {
            await using var audit = Sql(db,"""
                INSERT INTO market_audit(actor,action,reference) VALUES($1,'confirm-transfer',$2)
                """,operatorId,m.Id.ToString());
            await audit.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        if (m.Amount > 0) await RetryRecoveries(m.Charge,ct);
    }

    /// <summary>A payment <c>p</c> whose share the creator owes back: Stripe refused the reversal, and nobody has decided anything else.</summary>
    private const string Refused = """
        p.review AND p.hold='refused' AND p.payable<p.transferred+p.written_off AND NOT p.pending
            AND p.refund_requested_at IS NULL
            AND NOT EXISTS (SELECT FROM market_moves m WHERE m.charge=p.charge AND m.provider_id IS NULL)
        """;

    /// <summary>
    /// What a creator received within a day is in their Stripe balance until it goes to their bank. Reversals that Stripe
    /// refused earlier, because the balance was empty, are tried again as soon as what arrived since then covers them, the
    /// oldest first.
    /// </summary>
    /// <param name="charge">A payment whose share was just sent.</param>
    internal Task<object?> RetryRecoveries(string charge,CancellationToken ct) => Query($"""
        WITH sale AS (
          SELECT o.seller,p.currency FROM market_payments p JOIN market_orders o ON o.id=p.order_id WHERE p.charge=$1),
        owed AS (
          SELECT p.charge,p.review_since,sum(p.transferred+p.written_off-p.payable) OVER (ORDER BY p.review_since,p.charge) AS total
          FROM market_payments p JOIN market_orders o ON o.id=p.order_id
          JOIN sale ON sale.seller=o.seller AND sale.currency=p.currency
          WHERE {Refused}),
        sent AS (
          SELECT coalesce(sum(m.amount),0) AS total FROM market_moves m JOIN market_payments p ON p.charge=m.charge
          JOIN market_orders o ON o.id=p.order_id JOIN sale ON sale.seller=o.seller AND sale.currency=p.currency
          WHERE m.provider_id IS NOT NULL AND m.created_at>greatest(now()-interval '1 day',(SELECT max(review_since) FROM owed))),
        retried AS (
          UPDATE market_payments p SET review=false,hold=NULL,review_since=NULL,retry_at=now()
          FROM owed,sent WHERE p.charge=owed.charge AND owed.total<=sent.total AND p.review AND p.hold='refused' RETURNING p.charge)
        INSERT INTO market_audit(actor,action,reference,note) SELECT 'system','retry-recovery',charge,$1 FROM retried
        """,ct,charge);

    /// <summary>
    /// Keeps what buyers paid and creators haven't received in the operator's Stripe balance, as the minimum that
    /// automatic payouts to the operator's bank leave there (<c>Marketplace:ReserveShares</c>). Without it Stripe pays
    /// everything out within days, and refuses the transfers when the shares are due.
    /// </summary>
    public async Task ReserveShares(MarketplaceStripe stripe,CancellationToken ct)
    {
        if (!_policy.ReserveShares) return;
        // One look every ten minutes. Repeated once a day, in case somebody changed it in Stripe.
        if (await Query("""
            INSERT INTO market_reserve AS r(singleton,retry_at) VALUES(true,now()+interval '10 minutes')
            ON CONFLICT(singleton) DO UPDATE SET retry_at=excluded.retry_at WHERE r.retry_at<=now() RETURNING singleton
            """,ct) is null) return;
        await using var db = await Open(ct);
        await using var read = Sql(db,"""
            SELECT coalesce((SELECT jsonb_object_agg(currency,cash) FROM (
                SELECT b.currency,sum(b.cash) AS cash FROM market_payments p JOIN market_balances b ON b.charge=p.charge
                WHERE p.pending OR p.payable>p.transferred+p.written_off
                GROUP BY b.currency HAVING sum(b.cash)>0) due),'{}'::jsonb)::text,
              coalesce(amounts,'{}'::jsonb)::text,coalesce(set_at>now()-interval '1 day',false)
            FROM market_reserve
            """);
        Dictionary<string,long> due, before;
        await using (var row = await read.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct)) return;
            due = JsonSerializer.Deserialize<Dictionary<string,long>>(row.GetString(0))!;
            before = JsonSerializer.Deserialize<Dictionary<string,long>>(row.GetString(1))!;
            if (row.GetBoolean(2) && due.Count == before.Count && due.All(d => before.GetValueOrDefault(d.Key) == d.Value)) return;
        }
        if (due.Count == 0 && before.Count == 0) return;
        await stripe.VerifyPlatform(ct);
        await stripe.KeepBalance(due,before.Keys.Except(due.Keys),ct);
        await using var saved = Sql(db,"UPDATE market_reserve SET amounts=$1::jsonb,set_at=now()",JsonSerializer.Serialize(due));
        await saved.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> FlagUncertain(CancellationToken ct) =>
        Convert.ToInt32(await Query("""
            WITH flagged AS (UPDATE market_moves SET review=true WHERE provider_id IS NULL
              AND NOT review AND created_at <= now()-interval '20 hours' RETURNING id)
            INSERT INTO market_audit(actor,action,reference) SELECT 'system','reconcile-transfer',id::text FROM flagged
            RETURNING 1
            """,ct));
}
