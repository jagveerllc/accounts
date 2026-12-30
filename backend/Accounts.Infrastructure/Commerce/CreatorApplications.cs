using Accounts.Application.Commerce;
using Accounts.Domain.Common;
using Jagveer.Platform.Contracts.Accounts;

namespace Accounts.Infrastructure.Commerce;

public sealed partial class MarketStore
{
    public async Task<CreatorPolicy> CreatorPolicyAsync(CancellationToken ct)
    {
        await using var db = await Open(ct);
        await using var cmd = Sql(db, """
            SELECT basis_points,minimum_cents,maximum_cents,payout_cents,hold_days,refund_days,revision
            FROM market_creator_policy WHERE singleton
            """);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new InvalidOperationException("The seller agreement needs a marketplace policy.");
        return new(r.GetInt32(0),r.GetInt64(1),r.GetInt64(2),r.GetInt64(3),r.GetInt32(4),r.GetInt32(5),r.GetInt32(6));
    }

    public async Task<bool> SellerApprovedAsync(string accountId, CancellationToken ct) =>
        _policy.CreatorMarketplace && await Query("""
            SELECT EXISTS (SELECT FROM market_seller_applications a
                JOIN "Accounts" u ON u."Id"=a.account_id
                LEFT JOIN market_sellers s ON s.owner_id=a.account_id
                WHERE a.account_id=$1 AND a.status='approved' AND a.country='US' AND a.terms=$2
                    AND a.terms_url=$3 AND u."EmailVerified" AND u."DeletedAt" IS NULL
                    AND EXISTS (SELECT FROM market_seller_consents c JOIN market_creator_policy p ON p.singleton
                        WHERE c.account_id=a.account_id AND c.terms=a.terms AND c.terms_url=a.terms_url
                          AND c.policy=to_jsonb(p)-'singleton')
                    AND NOT coalesce(s.suspended,false) AND coalesce(s.country,'US')='US')
            """,ct,accountId,_policy.CreatorTerms,_policy.CreatorTermsUrl) is true;

    public async Task<CreatorProgram?> CreatorProgramAsync(string accountId, CancellationToken ct)
    {
        if (!_policy.CreatorMarketplace) return null;
        var policy = await CreatorPolicyAsync(ct);
        if (!_policy.MatchesAgreement(policy)) return null;
        await using var db = await Open(ct);
        await using var cmd = Sql(db, """
            SELECT status, revision, terms, reason, submitted_at, terms_url,
                EXISTS (SELECT FROM market_seller_consents c WHERE c.account_id=a.account_id
                  AND c.terms=a.terms AND c.terms_url=a.terms_url AND c.policy->>'revision'=$2::text)
            FROM market_seller_applications a
            WHERE account_id=$1
            """,accountId,policy.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        ApplicationStatus? application = null;
        if (await r.ReadAsync(ct))
            application = new(r.GetString(0),r.GetInt32(1),r.GetBoolean(6) && r.GetString(5)==_policy.CreatorTermsUrl ? r.GetString(2) : "",
                r.IsDBNull(3) ? null : r.GetString(3),r.GetDateTime(4));
        return new(_policy.CreatorTerms,_policy.CreatorTermsUrl,policy,application);
    }

    /// <summary>What this person still has to do before their work can be sold.</summary>
    public async Task<string> SellerStepAsync(string accountId, string subject, CancellationToken ct)
    {
        if (!await SellerApprovedAsync(accountId,ct))
            return (await CreatorProgramAsync(accountId,ct))?.Application?.Status switch
            {
                null => SellerStep.Apply, "pending" => SellerStep.Review, _ => SellerStep.Attention
            };
        return await CreatorPayoutStatusAsync(await SellerAsync(subject,ct),true,ct) == "ready" ? SellerStep.Ready : SellerStep.Payouts;
    }

    public async Task ApplyToSellAsync(string accountId, SellerApplication input, CancellationToken ct)
    {
        var pin = _policy.ExpectedCreatorPolicy;
        if (!_policy.CreatorMarketplace || pin != null && pin.Terms != _policy.CreatorTerms)
            throw DomainException.Forbidden("seller-unavailable","Seller applications are unavailable.");
        if (input.Terms != _policy.CreatorTerms || input.TermsUrl != _policy.CreatorTermsUrl ||
            input.Country != "US" || !input.Adult || !input.OwnsRights ||
            !input.AcceptsTerms || input.Description?.Trim() is not { Length: >= 10 and <= 1000 } description ||
            input.Description.Length > 1000 || description.Any(c => char.IsControl(c) && c is not ('\n' or '\r')) ||
            input.Revision < 0)
            throw DomainException.Invalid("seller-application","Review the current terms and complete all required declarations.");

        await using var db = await Open(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await using var eligible = Sql(db, """
            SELECT 1 FROM "Accounts" u WHERE u."Id"=$1 AND u."DeletedAt" IS NULL AND u."EmailVerified"
                AND NOT EXISTS (SELECT FROM market_sellers s WHERE s.owner_id=$1 AND (s.suspended OR s.country<>'US'))
            FOR UPDATE
            """, accountId);
        if (await eligible.ExecuteScalarAsync(ct) is not int)
            throw DomainException.Forbidden("seller-ineligible","Verify your email and check account eligibility.");
        // A declined application can be revised. A suspended seller cannot self-reinstate by accepting new terms.
        await using var apply = Sql(db, """
            WITH accepted AS (
                SELECT to_jsonb(p)-'singleton' AS policy FROM market_creator_policy p WHERE revision=$6
                  AND ($7::integer IS NULL OR (basis_points,minimum_cents,maximum_cents,payout_cents,hold_days,refund_days)
                       = ($7,$8,$9,$10,$11,$12)) FOR SHARE
            ), submitted AS (
                INSERT INTO market_seller_applications AS a(account_id,status,terms,terms_url,country,description,revision)
                SELECT $1,'pending',$2,$3,'US',$4,1 FROM accepted
                WHERE $5=0 OR EXISTS (SELECT FROM market_seller_applications WHERE account_id=$1)
                ON CONFLICT(account_id) DO UPDATE SET status='pending',terms=$2,terms_url=$3,description=$4,
                    revision=a.revision+1,reason=NULL,submitted_at=now(),updated_at=now()
                WHERE a.revision=$5 AND a.status<>'suspended' AND
                    (a.status='declined' OR a.terms<>$2 OR a.terms_url<>$3 OR NOT EXISTS (
                        SELECT FROM market_seller_consents c WHERE c.account_id=$1 AND c.terms=$2
                          AND c.terms_url=$3 AND c.policy->>'revision'=$6::text))
                RETURNING account_id,revision,terms,terms_url,country
            )
            INSERT INTO market_seller_consents(account_id,revision,terms,terms_url,country,adult,owns_rights,accepts_terms,policy)
              SELECT account_id,revision,terms,terms_url,country,true,true,true,policy FROM submitted CROSS JOIN accepted
            """,accountId,input.Terms,_policy.CreatorTermsUrl,description,input.Revision,input.PolicyRevision,
            pin?.BasisPoints,pin?.MinimumCents,pin?.MaximumCents,pin?.PayoutCents,pin?.HoldDays,pin?.RefundDays);
        if (await apply.ExecuteNonQueryAsync(ct) != 1)
            throw DomainException.Conflict("seller-application-changed","Refresh your application to see its current status.");
        await tx.CommitAsync(ct);
    }
}
