using Accounts.Application.Commerce;
using Accounts.Application.Entitlements;
using Accounts.Domain.Workspaces;
using Accounts.Infrastructure.Stripe;
using Jagveer.Platform.Contracts.Accounts;
using Npgsql;

namespace Accounts.Infrastructure.Commerce;

public sealed partial class MarketStore
{
    private static string OfferId(Guid listing) => $"listing-{listing:N}";

    /// <summary>Only Price leaves Accounts. Stripe and seller identity are derived from the listing.</summary>
    public sealed record CreatorQuote(CommerceQuotedOffer Price, SaleOffer Offer, CreatorTerms Terms, string Payee);

    // Checkout verifies the one selected destination independently at the provider. Do not look up
    // every other merchant whose work this buyer happened to see in the last fifteen minutes.
    public async Task<CreatorQuote?> CreatorCheckoutQuoteAsync(string? subject, string offerId, CancellationToken ct)
    {
        if (subject == null || !_policy.CreatorMarketplace || !_policy.AcceptOrders ||
            !offerId.StartsWith("listing-",StringComparison.Ordinal) ||
            !Guid.TryParseExact(offerId.AsSpan(8),"N",out var listing) || OfferId(listing) != offerId) return null;
        var policy = await CreatorPolicyAsync(ct);
        if (!_policy.Permits("US","usd",policy.HoldDays)) return null;
        await using var db = await Open(ct);
        return (await ReadOffers(db, policy, subject, null, ct, listing)).SingleOrDefault();
    }

    public async Task<string?> CreatorPayoutStatusAsync(Enrolled? seller, bool approved, CancellationToken ct)
    {
        if (!_policy.CreatorMarketplace) return null;
        if (seller?.Suspended == true) return "suspended";
        if (!approved) return null;
        if (seller?.StripeId is not { } id) return "not-started";
        var policy = await CreatorPolicyAsync(ct);
        var states = await CheckPayouts([id], policy, ct);
        return !states.TryGetValue(id, out var ready) ? "unavailable" : ready ? "ready" : "needs-attention";
    }

    private async Task<Dictionary<string,bool>> CheckPayouts(IEnumerable<string> destinations,
        CreatorPolicy policy, CancellationToken ct, bool recent = false) =>
        payoutChecks == null ? [] : await payoutChecks.ReadAsync(destinations,_policy,policy.HoldDays,ct,recent);

    public async Task<IReadOnlyList<CreatorQuote>> CreatorOffersAsync(string? subject, CancellationToken ct,
        CommerceQuoteRequest? request = null)
    {
        if (!_policy.CreatorMarketplace || !_policy.AcceptOrders) return [];
        if (request != null && !CreatorProduct(request.Product)) return [];
        var policy = await CreatorPolicyAsync(ct);
        if (!_policy.Permits("US", "usd", policy.HoldDays)) return [];
        // Release all connections and locks during Stripe calls, then recheck the exact
        // seller, revision, admission and policy in the transaction issuing the quote.
        List<CreatorQuote> candidates;
        await using (var read = await Open(ct))
            candidates = await ReadOffers(read, policy, subject, request, ct);
        if (candidates.Count == 0) return [];
        var states = await CheckPayouts(candidates.Select(c => c.Payee),policy,ct,recent: true);
        var ready = candidates.Where(c => states.GetValueOrDefault(c.Payee))
            .Select(c => (c.Terms.Listing,c.Price.Revision,c.Payee)).ToHashSet();
        if (ready.Count == 0) return [];
        await using var db = await Open(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        var offers = await ReadOffers(db, policy, subject, request, ct);
        offers.RemoveAll(c => !ready.Contains((c.Terms.Listing,c.Price.Revision,c.Payee)));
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
        CommerceQuoteRequest? request, CancellationToken ct, Guid? listing = null)
    {
        if (!_policy.MatchesAgreement(policy)) return [];
        // Check the actual values on the locked row too. A repair outside Administration
        // could have changed them without incrementing the revision.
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
              AND (p.basis_points,p.minimum_cents,p.maximum_cents,p.payout_cents,p.hold_days,p.refund_days)
                  = ($9,$10,$11,$12,$13,$14)
            WHERE l.state='active' AND a.terms=$2 AND a.terms_url=$3
              AND EXISTS (SELECT FROM market_seller_consents c WHERE c.account_id=a.account_id
                AND c.terms=a.terms AND c.terms_url=a.terms_url AND c.policy=to_jsonb(p)-'singleton')
              AND u."Sub" IS DISTINCT FROM $4::text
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
            request?.Product, request?.Resource, request?.Version, listing, policy.BasisPoints, policy.MinimumCents,
            policy.MaximumCents, policy.PayoutCents, policy.HoldDays, policy.RefundDays);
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
                  "including approved updates. Stopping new sales does not end your license. It ends with a refund, and " +
                  "can end if you break the terms or the title has to be taken down for legal or safety reasons.";
            license += policy.RefundDays switch
            {
                0 => " Contact support about refund requests.",
                1 => " Request a full refund within one day of payment.",
                _ => $" Request a full refund within {policy.RefundDays} days of payment."
            };
            var terms = new CreatorTerms(id, row.GetString(5), row.GetString(4), license,
                $"hosted-v1-{_policy.CreatorTerms}-{policy.Revision}", row.GetString(6), policy);
            var price = new CommerceQuotedOffer(OfferId(id), offer.Label, offer.Product, offer.Resource, offer.Kind,
                offer.Amount, offer.Currency, offer.Revision, policy.Commission(offer.Amount), license, terms.TermsVersion, terms.ArtifactType);
            offers.Add(new(price, offer, terms, row.GetString(11)));
        }
        await row.DisposeAsync();
        if (offers.Count != 0)
        {
            var admissions = await CurrentAdmissions(db, offers.Select(o => o.Offer.CreatorSub)
                .Concat(subject == null ? [] : [subject]), offers.Select(o => o.Offer.Product), ct);
            offers.RemoveAll(o => !admissions.Owners.Contains((o.Offer.Product, o.Offer.CreatorSub, o.Terms.WorkspaceId)) ||
                subject != null && !admissions.Members.Contains((o.Offer.Product, subject)));
        }
        return offers;
    }

    private sealed class Admissions
    {
        public HashSet<(string Product, string Subject)> Members { get; } = [];
        public HashSet<(string Product, string Subject, string Workspace)> Owners { get; } = [];
    }

    // Read the current role in the same transaction as reservation, after provider eligibility checks.
    // A seller must still own this exact workspace. A buyer needs admission in at least one live workspace.
    private async Task<Admissions> CurrentAdmissions(NpgsqlConnection db, IEnumerable<string> subjects,
        IEnumerable<string> products, CancellationToken ct)
    {
        var result = new Admissions();
        await using var cmd = Sql(db, """
            SELECT p.product,u."Sub",w."Id",m."Role",m."JoinedAt",d."Action",d."Profile",d."CreatedAt"
            FROM "Accounts" u JOIN "WorkspaceMembers" m ON m."AccountId"=u."Id"
            JOIN "Workspaces" w ON w."Id"=m."WorkspaceId" AND w."DeletedAt" IS NULL
            CROSS JOIN unnest($2::text[]) AS p(product)
            LEFT JOIN LATERAL (
              SELECT x."Action",x."Profile",x."CreatedAt" FROM "OperatorDecisions" x
              WHERE x."Target"=w."Id" AND x."Scope"=$3||p.product||':'||u."Id" AND x."ReplacedAt" IS NULL
              FOR SHARE
            ) d ON true
            WHERE u."Sub"=ANY($1) AND u."DeletedAt" IS NULL AND u."EmailVerified"
            FOR SHARE OF u,m,w
            """, subjects.Distinct().ToArray(), products.Distinct().ToArray(), InstanceMembership.Prefix);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            if (catalog?.FindProduct(rows.GetString(0)) is not { AcceptsSales: true } product) continue;
            var sub = rows.GetString(1);
            var role = InstanceMembership.EffectiveRole(product, sub, Enum.Parse<WorkspaceRole>(rows.GetString(3)),
                rows.GetDateTime(4), rows.IsDBNull(5) ? null : rows.GetString(5),
                rows.IsDBNull(6) ? null : rows.GetString(6), rows.IsDBNull(7) ? null : rows.GetDateTime(7));
            if (role != null) result.Members.Add((product.Key, sub));
            if (role == WorkspaceRole.Owner) result.Owners.Add((product.Key, sub, rows.GetString(2)));
        }
        return result;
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
        var policy = creator.Policy;
        if (!CreatorProduct(order.Terms.Offer.Product) || !CanSell(order.Terms.Offer) ||
            !_policy.MatchesAgreement(policy) ||
            creator.TermsVersion != $"hosted-v1-{_policy.CreatorTerms}-{policy.Revision}") return false;
        await using var db = await Open(ct);
        await using var check = Sql(db, """
            SELECT b."Sub" FROM market_listings l
              JOIN "Accounts" b ON b."Id"=$6 AND b."DeletedAt" IS NULL AND b."EmailVerified"
              JOIN market_seller_applications a ON a.account_id=l.owner_id AND a.status='approved'
              JOIN market_sellers s ON s.owner_id=l.owner_id AND NOT s.suspended
              JOIN "Accounts" u ON u."Id"=l.owner_id AND u."DeletedAt" IS NULL AND u."EmailVerified"
              JOIN "Workspaces" w ON w."Id"=l.workspace_id AND w."DeletedAt" IS NULL
              JOIN "WorkspaceMembers" m ON m."WorkspaceId"=w."Id" AND m."AccountId"=u."Id" AND m."Role"='Owner'
              JOIN market_creator_policy p ON p.singleton AND p.revision=$9
              AND (p.basis_points,p.minimum_cents,p.maximum_cents,p.payout_cents,p.hold_days,p.refund_days)
                  = ($10,$11,$12,$13,$14,$15)
              WHERE l.id=$1 AND l.revision=$2 AND l.state='active' AND s.stripe_id=$3 AND a.terms=$4 AND a.terms_url=$5
                AND EXISTS (SELECT FROM market_seller_consents c WHERE c.account_id=a.account_id
                  AND c.terms=a.terms AND c.terms_url=a.terms_url AND c.policy=to_jsonb(p)-'singleton')
                AND l.owner_id=$7 AND u."Sub"=$8
            """, creator.Listing, order.Terms.Offer.Revision, order.Terms.CreatorAccount,
            _policy.CreatorTerms, _policy.CreatorTermsUrl, order.Buyer, order.Seller, order.Terms.Offer.CreatorSub,
            policy.Revision, policy.BasisPoints, policy.MinimumCents, policy.MaximumCents, policy.PayoutCents,
            policy.HoldDays, policy.RefundDays);
        if (await check.ExecuteScalarAsync(ct) is not string buyer) return false;
        var offer = order.Terms.Offer;
        var admissions = await CurrentAdmissions(db, [buyer, offer.CreatorSub], [offer.Product], ct);
        return admissions.Owners.Contains((offer.Product, offer.CreatorSub, creator.WorkspaceId)) &&
            admissions.Members.Contains((offer.Product, buyer));
    }
}
