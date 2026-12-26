using Accounts.Application.Commerce;
using Accounts.Application.Common;
using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Commerce;

/// <inheritdoc cref="IMarketplaceRecords"/>
/// <remarks>The tables exist only in PostgreSQL (the API tests' SQLite has none), so elsewhere there are no records.</remarks>
public sealed class MarketplaceRecords(AccountsDbContext db, IOptions<MarketplaceOptions> options) : IMarketplaceRecords
{
    private sealed record Backlog(string Outbox, int Pending, DateTime? Oldest, int? Retrying, int GivenUp);

    public async Task<IReadOnlyList<OutboxBacklog>> BacklogAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled || !db.Database.IsNpgsql()) return [];
        // Given up: what only an operator can settle (docs/marketplace.md, "Reconcile and recover").
        var rows = await db.Database.SqlQuery<Backlog>($"""
            SELECT {Outboxes.MarketplaceEvents} AS "Outbox",
                (count(*) FILTER (WHERE attempts<20))::int AS "Pending",
                min(received_at) FILTER (WHERE attempts<20) AS "Oldest",
                (count(*) FILTER (WHERE attempts BETWEEN 1 AND 19))::int AS "Retrying",
                (count(*) FILTER (WHERE attempts>=20))::int AS "GivenUp"
            FROM market_inbox WHERE processed_at IS NULL AND order_id IS NOT NULL
            UNION ALL
            SELECT {Outboxes.MarketplaceTransfers},(count(*) FILTER (WHERE NOT review))::int,
                min(created_at) FILTER (WHERE NOT review),NULL,(count(*) FILTER (WHERE review))::int
            FROM market_moves WHERE provider_id IS NULL
            UNION ALL
            SELECT {Outboxes.MarketplaceReviews},count(*)::int,min(since),NULL,0
            FROM (
              SELECT coalesce(review_since,checked_at) AS since FROM market_payments WHERE review
              UNION ALL SELECT created_at FROM market_sellers WHERE stripe_id IS NULL AND created_at<=now()-interval '20 hours'
              UNION ALL SELECT created_at FROM market_orders WHERE NOT closed AND session_id IS NULL AND created_at<=now()-interval '20 hours'
            ) waiting
            """).ToListAsync(cancellationToken);
        return rows.Select(r => new OutboxBacklog(r.Outbox, r.Pending, r.Oldest, r.Retrying,
            r.Outbox == Outboxes.MarketplaceReviews ? null : r.GivenUp)).ToList();
    }

    public IAsyncEnumerable<MarketplaceOrderRecord> OrdersAsync(string accountId) =>
        !db.Database.IsNpgsql() ? AsyncEnumerable.Empty<MarketplaceOrderRecord>() :
        db.Database.SqlQuery<MarketplaceOrderRecord>($"""
            SELECT o.id AS "Id",o.buyer={accountId} AS "Bought",o.product AS "Product",o.resource AS "Resource",
                o.kind AS "Kind",coalesce(o.terms->'offer'->>'label',o.offer) AS "Label",o.created_at AS "CreatedAt",
                o.closed AS "Closed",p.paid_at AS "PaidAt",p.currency AS "Currency",p.gross AS "Gross",p.tax AS "Tax",
                p.refunded AS "Refunded",p.disputed AS "Disputed",
                CASE WHEN o.seller={accountId} THEN p.payable END AS "CreatorShare",
                CASE WHEN o.seller={accountId} THEN p.transferred END AS "Transferred",
                CASE WHEN o.buyer={accountId} THEN (SELECT min(created_at) FROM market_audit
                    WHERE action='refund-request' AND (reference=p.charge OR
                      (reference=o.id::text AND p.charge=(SELECT previous.charge FROM market_payments previous
                        WHERE previous.order_id=o.id AND previous.paid_at<=market_audit.created_at
                        ORDER BY previous.paid_at DESC,previous.charge DESC LIMIT 1)))) END AS "RefundRequestedAt"
            FROM market_orders o LEFT JOIN market_payments p ON p.order_id=o.id
            WHERE o.buyer={accountId} OR o.seller={accountId}
            ORDER BY o.created_at,o.id,p.paid_at,p.charge
            """).AsAsyncEnumerable();

    public Task<MarketplaceCreatorRecord?> CreatorAsync(string accountId, CancellationToken cancellationToken) =>
        !db.Database.IsNpgsql() ? Task.FromResult<MarketplaceCreatorRecord?>(null) :
        db.Database.SqlQuery<MarketplaceCreatorRecord>($"""
            SELECT country AS "Country",stripe_id AS "StripeAccount",suspended AS "Suspended",created_at AS "CreatedAt"
            FROM market_sellers WHERE owner_id={accountId}
            """).SingleOrDefaultAsync(cancellationToken);

    public IAsyncEnumerable<MarketplacePayoutRecord> PayoutsAsync(string accountId) =>
        !db.Database.IsNpgsql() ? AsyncEnumerable.Empty<MarketplacePayoutRecord>() :
        db.Database.SqlQuery<MarketplacePayoutRecord>($"""
            SELECT p.provider_id AS "Id",p.amount AS "Amount",p.currency AS "Currency",p.status AS "Status",
                p.arrival AS "Arrival",p.failure AS "Failure"
            FROM market_payouts p JOIN market_sellers s ON s.stripe_id=p.seller
            WHERE s.owner_id={accountId} ORDER BY p.arrival,p.provider_id
            """).AsAsyncEnumerable();
}
