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

    public async Task<MarketplaceWaiting?> WaitingAsync(CancellationToken cancellationToken) =>
        options.Value is not { Enabled: true, CreatorMarketplace: true } || !db.Database.IsNpgsql() ? null :
        await db.Database.SqlQuery<MarketplaceWaiting>($"""
            SELECT (SELECT count(*)::int FROM market_seller_applications a JOIN "Accounts" u ON u."Id"=a.account_id AND u."DeletedAt" IS NULL
                WHERE a.status='pending') AS "Applications",
              (SELECT count(*)::int FROM market_listings l JOIN "Accounts" u ON u."Id"=l.owner_id AND u."DeletedAt" IS NULL
                WHERE l.state='pending') AS "Listings",
              (SELECT count(*)::int FROM market_support_cases WHERE due_at IS NOT NULL) AS "Cases",
              (SELECT count(*)::int FROM market_payments WHERE review) AS "Payments",
              ((SELECT count(*) FROM market_moves WHERE review AND provider_id IS NULL)
                +(SELECT count(*) FROM market_inbox WHERE processed_at IS NULL AND attempts>=20)
                +(SELECT count(*) FROM market_orders WHERE NOT closed AND session_id IS NULL AND created_at<=now()-interval '20 hours')
                +(SELECT count(*) FROM market_sellers WHERE stripe_id IS NULL AND created_at<=now()-interval '20 hours'))::int AS "Unsettled",
              (SELECT count(*)::int FROM market_payments WHERE balance_short AND payable>transferred+written_off) AS "Short",
              (SELECT min(due_at) FROM market_support_cases WHERE due_at IS NOT NULL) AS "CaseDue",
              -- A case nobody has answered yet, or a payment that an event put on hold.
              greatest((SELECT max(updated_at) FROM market_support_cases WHERE due_at IS NOT NULL AND (owner_id IS NULL OR status<>'escalated')),
                (SELECT max(review_since) FROM market_payments WHERE review)) AS "LastUrgent"
            """).SingleAsync(cancellationToken);

    public IAsyncEnumerable<MarketplaceOrderRecord> OrdersAsync(string accountId) =>
        !db.Database.IsNpgsql() ? AsyncEnumerable.Empty<MarketplaceOrderRecord>() :
        db.Database.SqlQuery<MarketplaceOrderRecord>($"""
            SELECT o.id AS "Id",o.buyer={accountId} AS "Bought",o.product AS "Product",o.resource AS "Resource",
                o.kind AS "Kind",coalesce(o.terms->'offer'->>'label',o.offer) AS "Label",o.created_at AS "CreatedAt",
                o.closed AS "Closed",p.paid_at AS "PaidAt",p.currency AS "Currency",p.gross AS "Gross",p.tax AS "Tax",
                p.refunded AS "Refunded",p.disputed AS "Disputed",
                CASE WHEN o.buyer={accountId} THEN p.tax_region END AS "TaxRegion",
                (o.terms->'offer'->>'revision')::int AS "Revision",o.terms->'creator'->>'version' AS "Version",
                o.terms->'creator'->>'license' AS "License",o.terms->'creator'->>'termsVersion' AS "TermsVersion",
                CASE WHEN o.buyer={accountId} THEN (o.terms->'creator'->>'adult')::boolean END AS "Adult",
                CASE WHEN o.buyer={accountId} THEN o.terms->'creator'->>'buyerCountry' END AS "BuyerCountry",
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

    public Task<MarketplaceApplicationRecord?> ApplicationAsync(string accountId, CancellationToken cancellationToken) =>
        !db.Database.IsNpgsql() ? Task.FromResult<MarketplaceApplicationRecord?>(null) :
        db.Database.SqlQuery<MarketplaceApplicationRecord>($"""
            SELECT status AS "Status",revision AS "Revision",terms AS "Terms",terms_url AS "TermsUrl",
                description AS "Description",country AS "Country",submitted_at AS "SubmittedAt",updated_at AS "UpdatedAt",
                reason AS "Reason" FROM market_seller_applications WHERE account_id={accountId}
            """).SingleOrDefaultAsync(cancellationToken);

    public IAsyncEnumerable<MarketplaceConsentRecord> ConsentsAsync(string accountId) =>
        !db.Database.IsNpgsql() ? AsyncEnumerable.Empty<MarketplaceConsentRecord>() :
        db.Database.SqlQuery<MarketplaceConsentRecord>($"""
            SELECT revision AS "Revision",terms AS "Terms",terms_url AS "TermsUrl",country AS "Country",adult AS "Adult",
                owns_rights AS "OwnsRights",accepts_terms AS "AcceptsTerms",accepted_at AS "AcceptedAt",policy AS "Policy"
            FROM market_seller_consents WHERE account_id={accountId} ORDER BY revision
            """).AsAsyncEnumerable();

    public IAsyncEnumerable<MarketplaceRevisionRecord> RevisionsAsync(string accountId) =>
        !db.Database.IsNpgsql() ? AsyncEnumerable.Empty<MarketplaceRevisionRecord>() :
        db.Database.SqlQuery<MarketplaceRevisionRecord>($"""
            SELECT l.id AS "Listing",l.product AS "Product",l.resource AS "Resource",l.workspace_id AS "WorkspaceId",
                l.artifact_type AS "ArtifactType",l.kind AS "Kind",r.evidence->>'version' AS "Version",r.label AS "Label",
                r.amount AS "AmountUsdCents",r.revision AS "Revision",r.evidence->>'action' AS "Action",r.created_at AS "CreatedAt",
                CASE WHEN r.revision=l.revision THEN l.state END AS "CurrentState",
                CASE WHEN r.revision=l.revision THEN l.reason END AS "Reason"
            FROM market_listings l JOIN market_revisions r ON r.listing=l.id
            WHERE l.owner_id={accountId} ORDER BY r.created_at,l.id,r.revision
            """).AsAsyncEnumerable();

    public IAsyncEnumerable<MarketplaceSupportRecord> SupportAsync(string accountId) =>
        !db.Database.IsNpgsql() ? AsyncEnumerable.Empty<MarketplaceSupportRecord>() :
        db.Database.SqlQuery<MarketplaceSupportRecord>($"""
            SELECT h.order_id AS "OrderId",h.revision AS "Revision",h.reason AS "Reason",h.message AS "Message",
                h.status AS "Status",h.response AS "Response",h.updated_at AS "UpdatedAt",h.due_at AS "DueAt"
            FROM market_support_history h JOIN market_orders o ON o.id=h.order_id
            WHERE o.buyer={accountId} ORDER BY h.order_id,h.revision
            """).AsAsyncEnumerable();

    public IAsyncEnumerable<MarketplaceQuoteRecord> QuotesAsync(string accountId) =>
        !db.Database.IsNpgsql() ? AsyncEnumerable.Empty<MarketplaceQuoteRecord>() :
        db.Database.SqlQuery<MarketplaceQuoteRecord>($"""
            SELECT l.id AS "Listing",l.product AS "Product",l.resource AS "Resource",q.revision AS "Revision",
                q.policy_revision AS "PolicyRevision",q.expires_at AS "ExpiresAt"
            FROM market_quotes q JOIN market_listings l ON l.id=q.listing
            JOIN "Accounts" a ON q.subject=a."Sub" WHERE a."Id"={accountId} ORDER BY q.expires_at,q.listing
            """).AsAsyncEnumerable();
}
