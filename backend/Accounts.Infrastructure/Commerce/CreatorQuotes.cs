using Accounts.Application.Commerce;
using Accounts.Infrastructure.Stripe;
using Npgsql;

namespace Accounts.Infrastructure.Commerce;

public sealed partial class MarketStore
{
    private static string OfferId(Guid listing) => $"listing-{listing:N}";

    /// <summary>Only Price leaves Accounts. Stripe and seller identity are derived from the listing.</summary>
    public sealed record CreatorQuote(MarketplacePrice Price, SaleOffer Offer, CreatorTerms Terms, string Payee);

    public async Task<IReadOnlyList<CreatorQuote>> CreatorOffersAsync(string? subject, CancellationToken ct,
        QuoteRequest? request = null)
    {
        if (!_policy.CreatorMarketplace || _policy.Live || !_policy.AcceptOrders) return [];
        if (request != null && !CreatorProduct(request.Product)) return [];
        var policy = await CreatorPolicyAsync(ct);
        if (!_policy.Permits("US", "usd", policy.HoldDays)) return [];
        await using var db = await Open(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        var offers = await ReadOffers(db, policy, subject, request, ct);
        // A public product preview issues nothing. A signed quote authorizes only the exact revision shown.
        if (request != null && subject != null)
        {
            foreach (var offer in offers)
            {
                await using var save = Sql(db, """
                    INSERT INTO market_quotes(subject,listing,revision,policy_revision,expires_at)
                    VALUES ($1,$2,$3,$4,now()+interval '15 minutes')
                    ON CONFLICT(subject,listing) DO UPDATE SET revision=$3,policy_revision=$4,expires_at=excluded.expires_at
                    WHERE market_quotes.revision<>$3 OR market_quotes.policy_revision<>$4
                      OR market_quotes.expires_at<now()+interval '14 minutes'
                    """, subject, offer.Terms.Listing, offer.Price.Revision, policy.Revision);
                await save.ExecuteNonQueryAsync(ct);
            }
        }
        await tx.CommitAsync(ct);
        return offers;
    }

    // Quote display, checkout and insertion use one authority check. During order creation the rows stay locked
    // through the insert only. A provider call must never keep a seller, workspace or policy lock open.
    private async Task<List<CreatorQuote>> ReadOffers(NpgsqlConnection db, CreatorPolicy policy, string? subject,
        QuoteRequest? request, CancellationToken ct, Guid? listing = null)
    {
        await using var cmd = Sql(db, """
            SELECT l.id,l.product,l.resource,l.kind,l.version,l.artifact_type,l.workspace_id,l.revision,r.amount,r.label,
              u."Sub",s.stripe_id
            FROM market_listings l
            JOIN market_revisions r ON r.listing=l.id AND r.revision=l.revision
            JOIN market_seller_applications a ON a.account_id=l.owner_id AND a.status='approved'
            JOIN market_sellers s ON s.owner_id=l.owner_id AND s.stripe_id IS NOT NULL AND NOT s.suspended AND s.country='US'
            JOIN "Accounts" u ON u."Id"=l.owner_id AND u."DeletedAt" IS NULL AND u."EmailVerified"
            JOIN "Workspaces" w ON w."Id"=l.workspace_id AND w."DeletedAt" IS NULL
            JOIN "WorkspaceMembers" m ON m."WorkspaceId"=w."Id" AND m."AccountId"=u."Id" AND m."Role"='Owner'
            JOIN market_creator_policy p ON p.singleton AND p.revision=$1
            WHERE l.state='active' AND a.terms=$2 AND a.terms_url=$3 AND u."Sub" IS DISTINCT FROM $4::text
              AND ($8::uuid IS NULL OR l.id=$8)
              AND (($5::text IS NOT NULL AND l.product=$5 AND l.resource=$6::text AND l.version=$7::text)
                OR ($5 IS NULL AND EXISTS (
                  SELECT FROM market_quotes q WHERE q.subject=$4 AND q.listing=l.id AND q.revision=l.revision
                    AND q.policy_revision=p.revision AND q.expires_at>clock_timestamp())))
              AND (l.kind='tip' OR NOT EXISTS (
                SELECT FROM market_orders o JOIN market_payments pay ON pay.order_id=o.id
                JOIN "Accounts" b ON b."Id"=o.buyer AND b."Sub"=$4
                WHERE o.product=l.product AND o.resource=l.resource AND o.kind<>'tip' AND pay.entitled
                  AND (pay.valid_until IS NULL OR pay.valid_until>now())))
            ORDER BY l.id FOR SHARE OF l,a,s,u,w,m,p
            """, policy.Revision, _policy.CreatorTerms, _policy.CreatorTermsUrl, subject,
            request?.Product, request?.Resource, request?.Version, listing);
        await using var row = await cmd.ExecuteReaderAsync(ct);
        var offers = new List<CreatorQuote>();
        while (await row.ReadAsync(ct))
        {
            var offer = new SaleOffer
            {
                Product = row.GetString(1), Resource = row.GetString(2), Kind = row.GetString(3),
                Revision = row.GetInt32(7), Currency = "usd", Amount = row.GetInt64(8),
                Label = row.GetString(9), CreatorSub = row.GetString(10), Enabled = true
            };
            var id = row.GetGuid(0);
            if (!CreatorProduct(offer.Product) || !CanSell(offer) || !policy.Allows(offer.Amount) ||
                LegacyResource(offer.Product, offer.Resource) || _policy.Offers.ContainsKey(OfferId(id))) continue;
            var license = offer.Kind == "tip"
                ? "An optional one-time tip. It grants no access."
                : "The platform operator licenses this work to you for personal, nontransferable hosted access, " +
                  "including approved updates. Stopping new sales does not end your license.";
            license += policy.RefundDays switch
            {
                0 => " Contact support about refund requests.",
                1 => " Request a full refund within one day of payment.",
                _ => $" Request a full refund within {policy.RefundDays} days of payment."
            };
            var terms = new CreatorTerms(id, row.GetString(5), row.GetString(4), license,
                $"hosted-v1-{_policy.CreatorTerms}-{policy.Revision}", row.GetString(6), policy);
            var price = new MarketplacePrice(OfferId(id), offer.Label, offer.Product, offer.Resource, offer.Kind,
                offer.Amount, offer.Currency, offer.Revision, policy.Commission(offer.Amount), license, terms.TermsVersion);
            offers.Add(new(price, offer, terms, row.GetString(11)));
        }
        return offers;
    }

    private async Task VerifyQuotedOrder(NpgsqlConnection db, string buyer, OrderTerms terms, CancellationToken ct)
    {
        var creator = terms.Creator!;
        await using var find = Sql(db, """
            SELECT "Sub" FROM "Accounts" WHERE "Id"=$1 AND "DeletedAt" IS NULL FOR SHARE
            """, buyer);
        if (await find.ExecuteScalarAsync(ct) is not string subject) throw ListingRules.Changed();
        var quoted = (await ReadOffers(db, creator.Policy, subject, null, ct, creator.Listing)).SingleOrDefault();
        if (quoted == null || quoted.Offer != terms.Offer || quoted.Payee != terms.CreatorAccount ||
            (quoted.Terms with { Adult = true, BuyerCountry = "US" }) != creator)
            throw ListingRules.Changed();
    }

    private async Task<bool> ListingOpenAsync(Order order, CancellationToken ct)
    {
        var creator = order.Terms.Creator!;
        if (!CreatorProduct(order.Terms.Offer.Product) || !CanSell(order.Terms.Offer)) return false;
        return await Query("""
            SELECT EXISTS (SELECT FROM market_listings l
              JOIN market_seller_applications a ON a.account_id=l.owner_id AND a.status='approved'
              JOIN market_sellers s ON s.owner_id=l.owner_id AND NOT s.suspended
              JOIN "Accounts" u ON u."Id"=l.owner_id AND u."DeletedAt" IS NULL AND u."EmailVerified"
              JOIN "Workspaces" w ON w."Id"=l.workspace_id AND w."DeletedAt" IS NULL
              JOIN "WorkspaceMembers" m ON m."WorkspaceId"=w."Id" AND m."AccountId"=u."Id" AND m."Role"='Owner'
              WHERE l.id=$1 AND l.revision=$2 AND l.state='active' AND s.stripe_id=$3 AND a.terms=$4 AND a.terms_url=$5)
            """, ct, creator.Listing, order.Terms.Offer.Revision, order.Terms.CreatorAccount,
            _policy.CreatorTerms, _policy.CreatorTermsUrl) is true;
    }
}
