using Accounts.Application.Administration;
using Accounts.Application.Catalog;
using Accounts.Domain.Entitlements;
using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Commerce;

/// <summary>Whether a seller is paid at all, final earnings and refused reversals: separate, independently approved decisions.</summary>
public sealed class CreatorBalanceResource(AccountsDbContext db, IOptions<AdministrationOptions> administration, TimeProvider clock,
    MarketplaceNotices notices)
    : ReviewedResource(db, administration, clock, Definition)
{
    public static AdminResource Definition { get; } = Define("balances",AdminGroups.Creators,"Payouts to sellers",
        "Hold a seller’s payouts, or review mature earnings and a closed seller’s refused recovery. Search by account or order ID.",
        [new("target","Seller"), new("kind","Type"), new("amount","Amount"), new("state","Status"), new("details","Details")],
        [new("closing","Closing balances",Queue: true), new("sellers","Sellers")],
        CreatorResource.Response("withhold","Hold payouts","remove"),
        new AdminAction("payout","Resume payouts","Send the seller’s shares again as they become due, and let them sell."),
        new AdminAction("qualify","Pay the final balance","Waive only the minimum balance for this payment. Include the closure case in the reason."),
        new AdminAction("absorb","Book an unrecoverable loss","Confirm the provider refused the reversal, no transfer is uncertain and recovery is exhausted. Cite the case and evidence in the reason."));

    private const string SellerPrefix = "seller-";

    protected override string ViewOf(AdminItem target) =>
        target.Id.StartsWith(SellerPrefix,StringComparison.Ordinal) ? "sellers" : "closing";

    private sealed record Payee(string Account, string? Handle, bool Held, long Owed);
    private sealed record Balance(Guid Id, string Seller, string Buyer, string Charge, long Amount, int Revision);

    protected override async Task<bool> IndependentAsync(string? scopeId, string actor, CancellationToken ct) =>
        scopeId?.StartsWith(SellerPrefix,StringComparison.Ordinal) == true ? scopeId != SellerPrefix + actor :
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
        // Apart from suspending sales: a seller who leaves in good standing still gets what they earned.
        var sellers = await db.Database.SqlQuery<Payee>($"""
            SELECT s.owner_id AS "Account",(SELECT w."Slug" FROM "WorkspaceMembers" m JOIN "Workspaces" w ON w."Id"=m."WorkspaceId"
                WHERE m."AccountId"=s.owner_id AND w."Kind"='Personal') AS "Handle",s.suspended AS "Held",coalesce((
                SELECT sum(p.payable-p.transferred-p.written_off) FROM market_orders o JOIN market_payments p ON p.order_id=o.id
                WHERE o.seller=s.owner_id AND o.terms ? 'creator' AND p.currency='usd' AND NOT p.pending
                  AND p.payable>p.transferred+p.written_off),0)::bigint AS "Owed"
            FROM market_sellers s JOIN "Accounts" a ON a."Id"=s.owner_id AND a."DeletedAt" IS NULL
            JOIN market_seller_applications q ON q.account_id=s.owner_id
            WHERE s.stripe_id IS NOT NULL AND ({query}='' OR s.owner_id={query} OR {SellerPrefix}||s.owner_id={query})
            ORDER BY s.suspended DESC,s.created_at,s.owner_id LIMIT 200
            """).ToListAsync(ct);
        return sellers.Select(s => Row(SellerPrefix+s.Account,CatalogProposal.Digest(new { s.Account, s.Held }),"Payouts","@"+s.Handle,
            s.Held ? "On hold" : "As they become due",s.Account,
            [s.Held ? "payout" : "withhold"],("amount",Usd(s.Owed) + " not sent yet")) with { ScopeId = SellerPrefix + s.Account })
            .Concat(rows.Select(b => Row(b.Id.ToString(),CatalogProposal.Digest(b),"Closing balance",b.Seller,
            b.Amount < 0 ? "Reversal refused" : "Awaiting threshold",
            $"Order {b.Id}",[b.Amount < 0 ? "absorb" : "qualify"],
            ("amount",Usd(Math.Abs(b.Amount)) + (b.Amount < 0 ? " not recovered" : " outstanding"))) with { ScopeId = b.Id.ToString() })).ToList();
    }

    protected override async Task<AdminItem> VerifyAsync(string target, string action, string? value,
        string[] staffIds, CancellationToken ct)
    {
        if (action is "withhold" or "payout" && target.StartsWith(SellerPrefix,StringComparison.Ordinal))
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT FROM market_sellers WHERE owner_id={target.Substring(SellerPrefix.Length)} FOR UPDATE",ct);
        else if (action is "qualify" or "absorb" && Guid.TryParseExact(target,"D",out var id))
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT FROM market_seller_applications a JOIN market_orders o ON a.account_id=o.seller
                    WHERE o.id={id} FOR UPDATE OF a;
                SELECT FROM market_payments WHERE order_id={id} FOR UPDATE
                """,ct);
        else throw Invalid();
        var item = (await TargetsAsync(target,ct)).SingleOrDefault() ?? throw Stale();
        foreach (var staff in staffIds)
            if (!await IndependentAsync(item.ScopeId,staff,ct)) throw Denied();
        return item;
    }

    protected override async Task ApplyAsync(StaffDecision request, string approver, CancellationToken ct)
    {
        if (request.Action is "withhold" or "payout")
        {
            var (held, account) = (request.Action == "withhold", request.Target[SellerPrefix.Length..]);
            if (await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE market_sellers SET suspended={held} WHERE owner_id={account} AND suspended<>{held}
                """,ct) != 1) throw Stale();
            // A share that waited is looked at again within the hour.
            await notices.TellAsync(request.Id,account,null,held ? "Your payouts are on hold" : "Your payouts continue",
                held ? request.Value + "\n\nWhat you earned stays recorded, and nothing new can be sold in the meantime." : null,
                "Open your seller settings",MarketplaceNotices.Selling,ct);
            return;
        }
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
