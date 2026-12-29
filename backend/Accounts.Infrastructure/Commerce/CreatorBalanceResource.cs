using Accounts.Application.Administration;
using Accounts.Application.Catalog;
using Accounts.Domain.Entitlements;
using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Commerce;

/// <summary>A final settlement can waive the threshold for one mature share. All other transfer gates remain.</summary>
public sealed class CreatorBalanceResource(AccountsDbContext db, IOptions<AdministrationOptions> administration, TimeProvider clock)
    : ReviewedResource(db, administration, clock, Definition)
{
    public static AdminResource Definition { get; } = Define("balances","Creator closing balances",
        "Test mode. After a seller stops sales, review remaining mature earnings by account or order ID.",
        new AdminAction("qualify","Request final settlement","Waive only the minimum balance for this payment. Include the closure case in the reason."));

    private sealed record Balance(Guid Id, string Seller, string Buyer, string Charge, long Amount, int Revision);

    protected override Task<bool> IndependentAsync(string? scopeId, string actor, CancellationToken ct) =>
        Task.FromResult(scopeId?.Split('|') is [var seller, var buyer] && actor != seller && actor != buyer);

    protected override async Task<List<AdminItem>> TargetsAsync(string query, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<Balance>($"""
            SELECT o.id AS "Id",o.seller AS "Seller",o.buyer AS "Buyer",p.charge AS "Charge",
                p.payable-p.transferred-p.written_off AS "Amount",p.revision AS "Revision"
            FROM market_orders o JOIN market_payments p ON p.order_id=o.id
            JOIN market_seller_applications a ON a.account_id=o.seller
            WHERE o.terms ? 'creator' AND p.currency='usd' AND p.payout_qualified_at IS NULL
              AND p.payable>p.transferred+p.written_off AND (p.disputed=0 OR p.released) AND p.release_at<=now()
              AND NOT p.review AND NOT p.pending AND p.refund_requested_at IS NULL
              AND NOT EXISTS(SELECT FROM market_moves m WHERE m.charge=p.charge AND m.provider_id IS NULL)
              AND (a.status='suspended' OR NOT EXISTS(
                SELECT FROM market_listings l WHERE l.owner_id=o.seller AND l.state='active'))
              AND ({query}='' OR o.seller={query} OR o.id::text={query})
            ORDER BY p.release_at,o.id LIMIT 200
            """).ToListAsync(ct);
        return rows.Select(b => Row(b.Id.ToString(),CatalogProposal.Digest(b),"Closing balance",b.Seller,
            "Awaiting threshold",$"Order {b.Id} · USD {b.Amount} cents outstanding",["qualify"])
            with { ScopeId = b.Seller + "|" + b.Buyer }).ToList();
    }

    protected override async Task<AdminItem> VerifyAsync(string target, string action, string? value,
        string[] staffIds, CancellationToken ct)
    {
        if (action != "qualify" || !Guid.TryParseExact(target,"D",out var id)) throw Invalid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT FROM market_orders o JOIN market_seller_applications a ON a.account_id=o.seller
            JOIN market_payments p ON p.order_id=o.id WHERE o.id={id} FOR UPDATE OF a,p
            """,ct);
        var item = (await TargetsAsync(target,ct)).SingleOrDefault() ?? throw Stale();
        foreach (var staff in staffIds)
            if (!await IndependentAsync(item.ScopeId,staff,ct)) throw Denied();
        return item;
    }

    protected override async Task ApplyAsync(StaffDecision request, string approver, CancellationToken ct)
    {
        var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE market_payments SET payout_qualified_at=now(),retry_at=now(),revision=revision+1
            WHERE order_id={Guid.Parse(request.Target)} AND payout_qualified_at IS NULL AND NOT review AND NOT pending
                AND release_at<=now() AND (disputed=0 OR released) AND refund_requested_at IS NULL
            """,ct);
        if (affected != 1) throw Stale();
    }
}
