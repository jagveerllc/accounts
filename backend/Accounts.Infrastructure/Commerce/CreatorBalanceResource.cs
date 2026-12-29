using Accounts.Application.Administration;
using Accounts.Application.Catalog;
using Accounts.Domain.Entitlements;
using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Commerce;

/// <summary>Final earnings and refused reversals are separate, independently approved decisions.</summary>
public sealed class CreatorBalanceResource(AccountsDbContext db, IOptions<AdministrationOptions> administration, TimeProvider clock)
    : ReviewedResource(db, administration, clock, Definition)
{
    public static AdminResource Definition { get; } = Define("balances","Creator closing balances",
        "Test mode. Review mature earnings or a closed seller’s refused recovery by account or order ID.",
        new AdminAction("qualify","Request final settlement","Waive only the minimum balance for this payment. Include the closure case in the reason."),
        new AdminAction("absorb","Book an unrecoverable loss","Confirm the provider refused the reversal, no transfer is uncertain and recovery is exhausted. Cite the case and evidence in the reason."));

    private sealed record Balance(Guid Id, string Seller, string Buyer, string Charge, long Amount, int Revision);

    protected override async Task<bool> IndependentAsync(string? scopeId, string actor, CancellationToken ct) =>
        Guid.TryParseExact(scopeId,"D",out var order) && await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS(
                SELECT FROM market_orders o WHERE o.id={order} AND o.seller<>{actor} AND o.buyer<>{actor}
                    AND o.terms->'creator'->>'workspaceId' IS NOT NULL
                    AND NOT EXISTS(SELECT FROM "WorkspaceMembers" m WHERE m."AccountId"={actor}
                        AND m."WorkspaceId"=o.terms->'creator'->>'workspaceId')
            ) AS "Value"
            """).SingleAsync(ct);

    protected override async Task<List<AdminItem>> TargetsAsync(string query, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<Balance>($"""
            SELECT o.id AS "Id",o.seller AS "Seller",o.buyer AS "Buyer",p.charge AS "Charge",
                p.payable-p.transferred-p.written_off AS "Amount",p.revision AS "Revision"
            FROM market_orders o JOIN market_payments p ON p.order_id=o.id
            JOIN "Accounts" s ON s."Id"=o.seller
            LEFT JOIN market_seller_applications a ON a.account_id=o.seller
            WHERE o.terms ? 'creator' AND p.currency='usd' AND NOT p.pending AND p.refund_requested_at IS NULL
              AND NOT EXISTS(SELECT FROM market_moves m WHERE m.charge=p.charge AND m.provider_id IS NULL)
              AND (
                (s."DeletedAt" IS NULL AND a.account_id IS NOT NULL AND p.payout_qualified_at IS NULL
                  AND p.payable>p.transferred+p.written_off AND (p.disputed=0 OR p.released)
                  AND p.release_at<=now() AND NOT p.review
                  AND (a.status='suspended' OR NOT EXISTS(
                    SELECT FROM market_listings l WHERE l.owner_id=o.seller AND l.state='active')))
                OR (s."DeletedAt" IS NOT NULL AND p.review AND p.hold='refused'
                  AND p.payable<p.transferred AND p.written_off=0 AND NOT p.guaranteed_refund
                  AND (SELECT a.note FROM market_audit a WHERE a.reference=p.charge
                      AND a.action IN ('review-recovery','reversal-refused')
                      ORDER BY a.seq DESC LIMIT 1)=(p.payable-p.transferred)::text)
              )
              AND ({query}='' OR o.seller={query} OR o.id::text={query})
            ORDER BY p.release_at,o.id LIMIT 200
            """).ToListAsync(ct);
        return rows.Select(b => Row(b.Id.ToString(),CatalogProposal.Digest(b),"Closing balance",b.Seller,
            b.Amount < 0 ? "Reversal refused" : "Awaiting threshold",
            $"Order {b.Id} · USD {Math.Abs(b.Amount)} cents " + (b.Amount < 0 ? "unrecovered" : "outstanding"),
            [b.Amount < 0 ? "absorb" : "qualify"]) with { ScopeId = b.Id.ToString() }).ToList();
    }

    protected override async Task<AdminItem> VerifyAsync(string target, string action, string? value,
        string[] staffIds, CancellationToken ct)
    {
        if (action is not ("qualify" or "absorb") || !Guid.TryParseExact(target,"D",out var id)) throw Invalid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT FROM market_seller_applications a JOIN market_orders o ON a.account_id=o.seller
                WHERE o.id={id} FOR UPDATE OF a;
            SELECT FROM market_payments WHERE order_id={id} FOR UPDATE
            """,ct);
        var item = (await TargetsAsync(target,ct)).SingleOrDefault() ?? throw Stale();
        foreach (var staff in staffIds)
            if (!await IndependentAsync(item.ScopeId,staff,ct)) throw Denied();
        return item;
    }

    protected override async Task ApplyAsync(StaffDecision request, string approver, CancellationToken ct)
    {
        if (request.Action == "absorb")
        {
            // VerifyAsync locked the exact payment before comparing the signed balance revision.
            // Reuse written_off so that a later provider correction can unwind the loss.
            var recorded = await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH loss AS (
                    UPDATE market_payments SET written_off=payable-transferred,review=false,
                        hold=NULL,review_since=NULL,revision=revision+1
                    WHERE order_id={Guid.Parse(request.Target)} AND review AND hold='refused'
                        AND payable<transferred AND written_off=0 AND NOT pending AND refund_requested_at IS NULL
                        AND NOT EXISTS(SELECT FROM market_moves m WHERE m.charge=market_payments.charge
                            AND m.provider_id IS NULL)
                    RETURNING charge,currency,written_off,revision
                ), journal AS (
                    INSERT INTO market_journal(reference,charge,currency,cash,seller,operator_fee,taxes)
                    SELECT 'writeoff:'||charge||':'||revision,charge,currency,0,written_off,-written_off,0 FROM loss
                )
                INSERT INTO market_audit(actor,action,reference,note)
                SELECT {approver},'absorb-loss',charge,{request.Id.ToString()} FROM loss
                """,ct);
            if (recorded != 1) throw Stale();
            return;
        }
        var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE market_payments SET payout_qualified_at=now(),retry_at=now(),revision=revision+1
            WHERE order_id={Guid.Parse(request.Target)} AND payout_qualified_at IS NULL AND NOT review AND NOT pending
                AND release_at<=now() AND (disputed=0 OR released) AND refund_requested_at IS NULL
            """,ct);
        if (affected != 1) throw Stale();
    }
}
