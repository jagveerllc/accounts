using System.Data;
using System.Text.Json;
using Accounts.Application.Commerce;
using Accounts.Application.Administration;
using Accounts.Application.Catalog;
using Accounts.Domain.Common;
using Accounts.Infrastructure.Stripe;
using Jagveer.Platform.Runtime.Database;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Accounts.Infrastructure.Commerce;

// A database connection is scoped to one query or short transaction, never the provider request.
public sealed partial class MarketStore(IOptions<DatabaseOptions> database, IOptions<MarketplaceOptions> options,
    MarketplaceNotices notices, ProductCatalog? catalog = null, IOptions<AdministrationOptions>? administration = null,
    CreatorPayoutChecks? payoutChecks = null)
{
    private readonly MarketplaceOptions _policy = options.Value;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public bool CanSell(SaleOffer offer) => _policy.AcceptOrders && offer.Enabled &&
        (catalog == null || catalog.FindProduct(offer.Product)?.AcceptsSales == true);

    private bool Suspended(string product) => catalog != null && catalog.FindProduct(product) is not { Suspended: false };

    public async Task VerifyDelegationAsync(CancellationToken ct)
    {
        await using var connection = await Open(ct);
    }

    private async Task<NpgsqlConnection> Open(CancellationToken ct)
    {
        var db = new NpgsqlConnection(database.Value.ConnectionString);
        try
        {
            await db.OpenAsync(ct);
            // A marketplace database belongs to exactly one operator, installation and Stripe mode.
            await using var check = Sql(db,"""
                SELECT installation=$1 AND platform=$2 AND live=$3 FROM market_binding
                """,_policy.InstallationId,_policy.PlatformAccount,_policy.Live);
            var bound = await check.ExecuteScalarAsync(ct);
            // With delegated review, a live installation is claimed only as its approval names it.
            if (bound == null && (!_policy.Live || administration?.Value is not { ManageMarketplace: true } review ||
                review.LiveMarketplace?.Matches(_policy) == true))
            {
                await using var claim = Sql(db,"""
                    INSERT INTO market_binding(singleton,installation,platform,live) VALUES(true,$1,$2,$3)
                    ON CONFLICT DO NOTHING
                    """,_policy.InstallationId,_policy.PlatformAccount,_policy.Live);
                await claim.ExecuteNonQueryAsync(ct);
                bound = await check.ExecuteScalarAsync(ct);
            }
            if (bound is not true) throw new InvalidOperationException("Marketplace database belongs to another installation or Stripe context.");
            return db;
        }
        catch { await db.DisposeAsync(); throw; }
    }

    private static NpgsqlCommand Sql(NpgsqlConnection db, string sql, params object?[] values)
    {
        var command = new NpgsqlCommand(sql, db);
        foreach (var v in values) command.Parameters.Add(new NpgsqlParameter { Value = v ?? DBNull.Value });
        return command;
    }

    private async Task<object?> Query(string sql, CancellationToken ct, params object?[] values)
    {
        await using var db = await Open(ct);
        await using var cmd = Sql(db, sql, values);
        return await cmd.ExecuteScalarAsync(ct);
    }

    public sealed record Enrolled(string OwnerId, string? StripeId, string Country, bool Suspended);

    public async Task<Enrolled?> SellerAsync(string subject, CancellationToken ct)
    {
        await using var db = await Open(ct);
        await using var cmd = Sql(db, """
            SELECT a."Id",s.stripe_id,s.country,s.suspended FROM market_sellers s
            JOIN "Accounts" a ON s.owner_id=a."Id" WHERE a."Sub"=$1 AND a."DeletedAt" IS NULL
            """, subject);
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        return new(row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1), row.GetString(2), row.GetBoolean(3));
    }

    public async Task<string> EnrollAsync(string owner, string country, MarketplaceStripe stripe, CancellationToken ct)
    {
        if (!_policy.Routes.Any(r => _policy.Permits(country, r.Currency, _policy.RefundDays)))
            throw DomainException.Invalid("route-unavailable", "The operator has not approved this payout route.");
        if (await Query("""
            SELECT "Email" FROM "Accounts" WHERE "Id"=$1 AND "EmailVerified" AND "DeletedAt" IS NULL
            """,ct,owner) is not string email || string.IsNullOrWhiteSpace(email))
            throw DomainException.Forbidden("verification-required","Verify your email before creator enrollment.");
        var prior = await Query("""
            INSERT INTO market_sellers(owner_id,country) VALUES($1,$2)
            ON CONFLICT(owner_id) DO UPDATE SET country=excluded.country
            WHERE market_sellers.country=excluded.country AND NOT market_sellers.suspended
            AND (market_sellers.stripe_id IS NOT NULL OR market_sellers.created_at>now()-interval '20 hours')
            RETURNING coalesce(stripe_id,'')||CASE WHEN tax_form THEN '' ELSE '?' END
            """, ct, owner, country);
        if (prior is not string account)
            throw DomainException.Conflict("enrollment-required", "Contact the operator to resolve enrollment.");
        var asked = !account.EndsWith('?');
        account = account.TrimEnd('?');
        // Keep the account before anything else is asked of Stripe: a second one would split the creator's money.
        if (account.Length == 0)
            account = (string?)await Query("""
                UPDATE market_sellers SET stripe_id=$2 WHERE owner_id=$1 AND NOT suspended
                    AND (stripe_id IS NULL OR stripe_id=$2) RETURNING stripe_id
                """, ct, owner, await stripe.CreateSeller(owner, country, email, ct))
                ?? throw DomainException.Conflict("seller-conflict", "Creator account changed.");
        if (!asked)
        {
            await stripe.RequestTaxForm(account, country, ct);
            await Query("UPDATE market_sellers SET tax_form=true WHERE owner_id=$1", ct, owner);
        }
        return account;
    }

    public sealed record Order(Guid Id, string Buyer, string Seller, OrderTerms Terms, string? Session, string? Subscription, bool Closed);

    public async Task<Order?> OrderAsync(Guid id, CancellationToken ct)
    {
        await using var db = await Open(ct);
        await using var query = Sql(db, """
            SELECT buyer,seller,terms::text,session_id,subscription,closed FROM market_orders WHERE id=$1
            """, id);
        await using var r = await query.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new(id, r.GetString(0), r.GetString(1), JsonSerializer.Deserialize<OrderTerms>(r.GetString(2),Json)!,
            r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetBoolean(5));
    }

    public async Task RequireOperatorPermitAsync(string buyer, SaleOffer offer, CancellationToken ct)
    {
        // A deep link is never an authorization. Start from a currently eligible product action.
        if (await Query("""
            SELECT EXISTS(SELECT 1 FROM market_permits p JOIN "Accounts" a ON a."Sub"=p.subject
              WHERE a."Id"=$1 AND a."DeletedAt" IS NULL AND p.product=$2 AND p.resource=$3 AND p.expires_at>now())
            """,ct,buyer,offer.Product,offer.Resource) is not true)
            throw DomainException.Forbidden("product-check-required","Open the offer in the product and try again.");
    }

    public async Task<string> StartAsync(Guid id, string buyer, Enrolled seller, string offerId,
        OrderTerms terms, MarketplaceStripe provider, CancellationToken ct)
    {
        if (seller.OwnerId == buyer || seller.Suspended || seller.StripeId is null)
            throw DomainException.Forbidden("invalid-seller", "Choose an available offer from a different creator.");
        var offer = terms.Offer;
        if (!CanSell(offer))
            throw DomainException.Conflict("sales-closed", "This instance is closed to new orders.");
        if (terms.Creator == null && offer.Kind != "tip")
            await RequireOperatorPermitAsync(buyer, offer, ct);
        var current = await ReserveOrder(id, buyer, seller, offerId, terms, ct);
        if (current is null)
        {
            var existing = await Query("""
                SELECT id FROM market_orders WHERE (id=$1 OR kind<>'tip') AND buyer=$2 AND seller=$3 AND offer=$4
                AND terms=$5::jsonb AND NOT closed AND (session_id IS NOT NULL OR created_at>now()-interval '20 hours')
                AND NOT EXISTS (SELECT 1 FROM market_payments p WHERE p.order_id=market_orders.id)
                ORDER BY created_at DESC LIMIT 1
                """, ct,id,buyer,seller.OwnerId,offerId,JsonSerializer.Serialize(terms,Json));
            if (existing is not Guid saved)
                throw DomainException.Conflict("order-exists", "Check your existing order or request assistance.");
            id = saved;
            if (await OrderAsync(id,ct) is { Session: { } active })
            {
                var previous = await provider.Session(active,ct);
                if (MarketplaceStripe.Text(previous,"id") != active ||
                    MarketplaceStripe.Text(previous,"metadata","installation") != _policy.InstallationId ||
                    MarketplaceStripe.Text(previous,"metadata","marketplace_order") != id.ToString("N"))
                    throw new InvalidDataException("Checkout identity mismatch.");
                if (MarketplaceStripe.Text(previous,"status") == "open" &&
                    MarketplaceStripe.Text(previous,"url") is { } resume)
                    return await CheckedUrl(resume, active);
                if (MarketplaceStripe.Text(previous,"status") == "expired")
                    await CloseExpired(id,active,previous,ct);
                throw DomainException.Conflict("order-exists","This Checkout Session has ended. Refresh your orders.");
            }
        }
        var session = await provider.Checkout(id, terms, await BuyerEmailAsync(buyer, terms, ct), ct);
        var sessionId = MarketplaceStripe.Text(session,"id") ?? throw new InvalidDataException();
        if (await Query("""
            UPDATE market_orders SET session_id=$2 WHERE id=$1 AND (session_id IS NULL OR session_id=$2)
            RETURNING id
            """, ct,id,sessionId) is null) throw new InvalidDataException("Checkout identity changed.");
        return await CheckedUrl(MarketplaceStripe.Text(session,"url") ?? throw new InvalidDataException("No checkout URL."), sessionId);

        // A sale can close while Stripe is answering. Keep the mapping so the worker can expire
        // the session or honor a racing capture, but do not hand an ineligible caller a payment URL.
        async Task<string> CheckedUrl(string url, string session)
        {
            if (terms.Creator != null && !await ListingOpenAsync(new Order(id, buyer, seller.OwnerId, terms, session, null, false), ct))
                throw ListingRules.Changed();
            return url;
        }
    }

    private async Task<string?> BuyerEmailAsync(string buyer, OrderTerms terms, CancellationToken ct) => terms.Creator == null ? null :
        await Query("""SELECT "Email" FROM "Accounts" WHERE "Id"=$1 AND "EmailVerified" AND "Email"<>''""", ct, buyer) as string;

    private async Task<object?> ReserveOrder(Guid id, string buyer, Enrolled seller, string offerId,
        OrderTerms terms, CancellationToken ct)
    {
        var offer = terms.Offer;
        await using var db = await Open(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (terms.Creator != null) await VerifyQuotedOrder(db, buyer, terms, ct);
        // Serialize the insert with account deletion's FOR UPDATE lock. If deletion
        // wins, the locked read filters out its tombstone. Otherwise deletion sees
        // the open order before its final blocker check. Never hold locks over Stripe.
        await using var reserve = Sql(db, """
            INSERT INTO market_orders(id,buyer,seller,product,resource,kind,offer,terms)
            SELECT $1,$2,$3,$4,$5,$6,$7,$8::jsonb
            WHERE (SELECT count(*) FROM (
              SELECT "Id" FROM "Accounts" WHERE "Id" IN ($2,$3) AND "DeletedAt" IS NULL
              ORDER BY "Id" FOR SHARE
            ) AS parties) = 2 AND ($6='tip' OR NOT EXISTS(
              SELECT 1 FROM market_orders o JOIN market_payments p ON p.order_id=o.id
              WHERE o.buyer=$2 AND o.product=$4 AND o.resource=$5 AND o.kind<>'tip'
                AND p.entitled AND (p.valid_until IS NULL OR p.valid_until>now())))
            ON CONFLICT DO NOTHING RETURNING id
            """, id, buyer, seller.OwnerId, offer.Product, offer.Resource, offer.Kind, offerId,
            JsonSerializer.Serialize(terms,Json));
        var current = await reserve.ExecuteScalarAsync(ct);
        await tx.CommitAsync(ct);
        return current;
    }

    public async Task<bool> AccessAsync(string product, string resource, string subject, CancellationToken ct)
    {
        // Only a product-bound service caller can ask for its own configured resource.
        if (Suspended(product)) return false;
        if (_policy.Offers.Values.Any(o => CanSell(o) && o.Kind != "tip" &&
            o.Product == product && o.Resource == resource))
            await Query("""
                INSERT INTO market_permits(subject,product,resource,expires_at)
                VALUES($1,$2,$3,now()+interval '15 minutes')
                ON CONFLICT(subject,product,resource) DO UPDATE SET expires_at=excluded.expires_at
                WHERE market_permits.expires_at < now()+interval '14 minutes'
                """,ct,subject,product,resource);
        return await EntitledAsync(product, resource, subject, ct);
    }

    public async Task<bool> EntitledAsync(string product, string resource, string subject, CancellationToken ct)
    {
        if (Suspended(product)) return false;
        return await Query("""
            SELECT EXISTS(SELECT FROM market_payments p JOIN market_orders o ON p.order_id=o.id
              JOIN "Accounts" a ON a."Id"=o.buyer
              WHERE a."Sub"=$1 AND a."DeletedAt" IS NULL AND o.product=$2 AND o.resource=$3
              AND o.kind<>'tip' AND p.entitled AND (p.valid_until IS NULL OR p.valid_until>now()))
            """,ct,subject,product,resource) is true;
    }

    /// <summary>The most that <see cref="OwnedAsync"/> names.</summary>
    public const int MaxOwned = 500;

    /// <summary>
    /// The resources of a product that <see cref="EntitledAsync"/> grants this person now, the latest purchase first. A
    /// renewal of a membership keeps its place.
    /// </summary>
    public async Task<string[]> OwnedAsync(string product, string subject, CancellationToken ct)
    {
        if (Suspended(product)) return [];
        return (string[])(await Query($"""
            SELECT coalesce(array_agg(owned.resource ORDER BY owned.bought DESC,owned.resource),ARRAY[]::text[]) FROM (
              SELECT o.resource,min(p.paid_at) AS bought
              FROM market_payments p JOIN market_orders o ON p.order_id=o.id JOIN "Accounts" a ON a."Id"=o.buyer
              WHERE a."Sub"=$1 AND a."DeletedAt" IS NULL AND o.product=$2
                AND o.kind<>'tip' AND p.entitled AND (p.valid_until IS NULL OR p.valid_until>now())
              GROUP BY o.resource ORDER BY bought DESC,o.resource LIMIT {MaxOwned}) owned
            """, ct, subject, product))!;
    }

    /// <summary>Which orders to read: everybody's for an operator, what a person sold, or what they bought.</summary>
    public enum OrderList { Everyone, Sales, Purchases, Memberships, Order }

    /// <param name="after">Purchases: the receipt that the page before ended with.</param>
    /// <param name="order">Order: the one to read, paid or not.</param>
    public async Task<JsonElement> OrdersAsync(string account, OrderList list, CancellationToken ct,
        string? after = null, Guid? order = null)
    {
        // A row is a payment. An order without one is somebody who left Stripe's page: only that buyer and an operator see it.
        var (rows, key) = list switch
        {
            OrderList.Everyone => ("($3::uuid IS NULL OR o.id=$3) ORDER BY o.created_at DESC,p.paid_at DESC LIMIT 100", (object?[])[order]),
            OrderList.Sales => ("o.seller=$1 AND p.charge IS NOT NULL ORDER BY p.paid_at DESC,p.charge DESC LIMIT 100", []),
            OrderList.Purchases => ("""
                o.buyer=$1 AND p.charge IS NOT NULL AND ($3::text IS NULL OR (p.paid_at,p.charge)<(
                  SELECT last.paid_at,last.charge FROM market_payments last JOIN market_orders mine ON mine.id=last.order_id
                  WHERE mine.buyer=$1 AND encode(sha256(convert_to(last.charge,'UTF8')),'hex')=$3))
                ORDER BY p.paid_at DESC,p.charge DESC LIMIT 50
                """, [after]),
            // One row for each, however many renewals and other purchases there are, so that it can always be cancelled.
            // It has no payment while the first invoice is still being confirmed.
            OrderList.Memberships => ("""
                o.buyer=$1 AND NOT o.closed AND o.subscription IS NOT NULL AND p.charge IS NOT DISTINCT FROM (
                  SELECT latest.charge FROM market_payments latest WHERE latest.order_id=o.id
                  ORDER BY latest.paid_at DESC,latest.charge DESC LIMIT 1)
                ORDER BY o.created_at DESC LIMIT 100
                """, []),
            _ => ("o.buyer=$1 AND o.id=$3 ORDER BY p.paid_at DESC LIMIT 100", [order])
        };
        var data = await Query($"""
            SELECT coalesce(jsonb_agg(CASE WHEN $2 OR page.creator THEN to_jsonb(page)
              ELSE to_jsonb(page) - ARRAY['payable','transferred','release_at','review','disputed','pending'] END),
              '[]'::jsonb)::text FROM (
              SELECT o.id,o.product,o.resource,o.kind,o.offer,o.created_at,o.closed,o.buyer=$1 AS buyer,
                o.seller=$1 AS creator,o.terms->'offer'->>'label' AS label, o.subscription IS NOT NULL AS recurring,
                CASE WHEN o.subscription IS NOT NULL THEN EXISTS (SELECT FROM market_audit a
                  WHERE a.reference=o.id::text AND a.action='cancel-membership') END AS ending,
                p.currency,p.gross,p.tax,p.refunded,p.disputed,p.payable,p.transferred,p.release_at,p.review,
                p.valid_until,p.entitled,p.pending,p.paid_at,
                o.terms->'creator'->>'artifactType' AS artifact_type,o.terms->'creator'->>'version' AS version,
                o.terms->'creator'->>'license' AS license,o.terms->'creator'->>'termsVersion' AS terms_version,
                o.terms->'offer'->'revision' AS revision,o.terms->'refundDays' AS refund_days,
                p.remedy_total,
                CASE WHEN o.buyer=$1 AND sc.order_id IS NOT NULL THEN jsonb_build_object(
                    'reason',sc.reason,'status',sc.status,'revision',sc.revision,'due_at',sc.due_at,
                    'response',sc.response) END AS support,
                CASE WHEN o.seller=$1 AND sc.order_id IS NOT NULL THEN
                    CASE WHEN sc.due_at IS NULL THEN 'closed' ELSE 'open' END END AS support_notice,
                CASE WHEN o.buyer=$1 OR $2 THEN coalesce(p.refund_requested_at,request.created_at) END AS refund_requested_at,
                CASE WHEN o.buyer=$1 OR $2 THEN p.guaranteed_refund END AS refund_guaranteed,
                CASE WHEN (o.buyer=$1 OR $2) AND p.charge IS NOT NULL THEN CASE
                  WHEN p.pending AND p.disputed>0 THEN 'disputed'
                  WHEN p.pending OR p.refund_uncertain THEN 'pending'
                  WHEN p.disputed>=p.gross THEN 'chargeback'
                  WHEN p.remedy_total>=p.gross THEN 'reconciled'
                  WHEN p.disputed>0 THEN 'disputed'
                  WHEN p.refunded=p.gross THEN 'refunded'
                  WHEN p.refund_notice='corrected' AND p.review THEN 'reopened'
                  WHEN p.refund_requested_at IS NOT NULL AND EXISTS (
                    SELECT FROM market_audit a WHERE a.reference=p.charge AND a.action='refund-reopened'
                      AND a.created_at>=p.refund_requested_at) THEN 'reopened'
                  WHEN p.refund_requested_at IS NOT NULL THEN 'requested'
                  WHEN request.created_at IS NULL THEN 'available'
                  WHEN EXISTS (SELECT FROM market_audit a WHERE a.reference=p.charge AND a.action='resolve-refund'
                    AND a.created_at>=request.created_at) THEN 'resolved'
                  ELSE 'requested' END END AS refund_status,
                CASE WHEN o.buyer=$1 THEN encode(sha256(convert_to(p.charge,'UTF8')),'hex') END AS receipt,
                CASE WHEN $2 THEN p.charge END AS charge,
                CASE WHEN $2 THEN p.balance_id END AS balance_id,
                CASE WHEN $2 THEN p.processing_fee
                     WHEN o.seller=$1 AND o.terms ? 'creator' THEN (SELECT -sum(processor_recovery)
                       FROM market_journal WHERE charge=p.charge AND reference LIKE 'state:%') END AS processing_fee,
                CASE WHEN $2 OR o.seller=$1 THEN (SELECT -sum(operator_fee) FROM market_journal
                    WHERE charge=p.charge AND reference LIKE 'state:%') END AS platform_fee,
                CASE WHEN $2 OR o.seller=$1 THEN p.balance_currency END AS balance_currency,
                CASE WHEN $2 OR o.seller=$1 THEN p.balance_amount END AS balance_amount,
                CASE WHEN $2 OR o.seller=$1 THEN p.exchange_rate END AS exchange_rate
              FROM market_orders o LEFT JOIN market_payments p ON p.order_id=o.id
              LEFT JOIN market_support_cases sc ON sc.order_id=o.id
              LEFT JOIN market_audit request ON request.reference=p.charge AND request.action='refund-request'
              WHERE {rows}
            ) page
            """, ct, [account, list == OrderList.Everyone, .. key]);
        return JsonSerializer.Deserialize<JsonElement>((string)data!);
    }

    /// <summary>Remembers that the buyer ended a membership. Stripe keeps it running until the time they paid for is over.</summary>
    public Task MembershipEndsAsync(string buyer, Guid order, CancellationToken ct) => Query("""
        INSERT INTO market_audit(actor,action,reference) SELECT $1,'cancel-membership',$2
        WHERE NOT EXISTS (SELECT FROM market_audit WHERE action='cancel-membership' AND reference=$2) RETURNING seq
        """, ct, buyer, order.ToString());

    /// <summary>The charge of a payment that this person made, by the <c>receipt</c> of <see cref="OrdersAsync"/>.</summary>
    public async Task<string?> ChargeAsync(string buyer, string receipt, CancellationToken ct) => (string?)await Query("""
        SELECT p.charge FROM market_payments p JOIN market_orders o ON o.id=p.order_id
        WHERE o.buyer=$1 AND encode(sha256(convert_to(p.charge,'UTF8')),'hex')=$2
        """, ct, buyer, receipt);

    public async Task<bool> RefundRequest(string owner, Guid id, string? receipt, CancellationToken ct)
    {
        var recorded = await Query("""
            WITH target AS (
              SELECT p.charge,o.buyer,o.terms,p.paid_at FROM market_orders o JOIN market_payments p ON p.order_id=o.id
              WHERE o.id=$1 AND o.buyer=$2 AND p.gross>p.refunded AND (p.pending OR greatest(p.disputed,p.remedy_total)<p.gross) AND (
                ($3::text IS NULL AND o.kind IN ('sale','tip')) OR encode(sha256(convert_to(p.charge,'UTF8')),'hex')=$3)
              FOR UPDATE OF p
            ), decided AS (
              SELECT t.charge FROM target t JOIN market_audit r ON r.reference=t.charge AND r.action='refund-request'
              JOIN market_audit a ON a.reference=t.charge AND a.action='resolve-refund' AND a.created_at>=r.created_at
              WHERE t.terms ? 'creator'
            ), request AS (
              INSERT INTO market_audit(actor,action,reference)
              SELECT buyer,'refund-request',charge FROM target WHERE NOT EXISTS (SELECT FROM decided)
              ON CONFLICT(action,reference) WHERE action IN ('refund-request','resolve-session','reconcile-transfer')
              DO UPDATE SET action=excluded.action RETURNING seq,reference,created_at
            ), held AS (
              UPDATE market_payments p SET review=true,review_since=coalesce(review_since,now()),
                refund_requested_at=r.created_at,revision=p.revision+1,
                guaranteed_refund=r.created_at<=t.paid_at+make_interval(days=>(t.terms->>'refundDays')::int)
              FROM request r JOIN target t ON t.charge=r.reference
              WHERE p.charge=t.charge AND t.terms ? 'creator' AND p.refund_requested_at IS NULL
            ) SELECT CASE WHEN EXISTS (SELECT FROM decided) THEN 0 ELSE (SELECT seq FROM request) END
            """,ct,id,owner,receipt);
        if (recorded is 0L)
            throw DomainException.Conflict("refund-decided",
                "This refund request was already answered. If something is new, write to us under this order’s help.");
        return recorded is long;
    }

    public async Task<JsonElement> Audit(CancellationToken ct)
    {
        var data = await Query("""
            SELECT coalesce(jsonb_agg(to_jsonb(q)), '[]'::jsonb)::text FROM
            (SELECT * FROM market_audit ORDER BY seq DESC LIMIT 100) q
            """,ct);
        return JsonSerializer.Deserialize<JsonElement>((string)data!);
    }
}
