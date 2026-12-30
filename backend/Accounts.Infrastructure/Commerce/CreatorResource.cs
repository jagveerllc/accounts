using System.Globalization;
using Accounts.Application.Administration;
using Accounts.Application.Catalog;
using Accounts.Application.Commerce;
using Accounts.Application.Common;
using Accounts.Domain.Entitlements;
using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Commerce;

/// <summary>Administration's generic review protocol: a request, then an approval of exactly that decision.</summary>
public sealed class CreatorResource(AccountsDbContext db, IOptions<AdministrationOptions> administration, TimeProvider clock,
    IOptions<MarketplaceOptions> market, IOptions<AppOptions> app, MarketplaceNotices notices)
    : ReviewedResource(db, administration, clock, Definition)
{
    internal static AdminAction Response(string id, string label, string? kind = null) =>
        new(id,label,"Provide a message for the seller. Keep internal review notes in the reason field.",
            Fields: [new("response","Message to seller","text",true,240)], Kind: kind);

    private static AdminAction Number(string id, string label, string units) =>
        new(id,label,"Apply to future orders after approval.",
            Fields: [new("value",units,"text",true,7)]);

    public static AdminResource Definition { get; } = Define("creators",AdminGroups.Creators,"Creator marketplace",
        "Search by account, title reference or listing ID. Review applications, offers and future policy. Each change needs approval.",
        [new("sellers","Sellers"), new("listings","Listings"), new("policy","Policy")],
        new("admit","Approve seller","Allow the applicant to start verified payout onboarding.",Kind: "approve"),
        Response("decline","Return application","reject"), Response("suspend","Suspend new sales","remove"),
        new("reinstate","Reinstate seller","Restore eligibility after review of the prior suspension."),
        new("accept","Approve listing","It goes on sale at once, at this price.",Kind: "approve"),
        Response("return","Return listing","reject"), Response("restrict","Stop listing","remove"),
        new("restore","Restore listing","It goes on sale again, at its last price."),
        Number("commission","Change commission","Basis points, 0 to 5000"),
        Number("minimum","Change minimum price","US cents, 50 or higher"),
        Number("maximum","Change maximum price","US cents, up to 999999"),
        Number("threshold","Change payout threshold","US cents, 0 to 1000000"),
        Number("hold","Change hold","Days before transfer, up to 90"),
        Number("window","Change refund window","Days, no longer than the hold"));

    protected override string ViewOf(AdminItem target) => target.Values["kind"] switch
    {
        "Seller" => "sellers", "Listing" => "listings", _ => "policy"
    };

    private sealed record Applicant(string Account, string? Handle, string Status, string Terms, string Url, string Description,
        int Revision, DateTime Submitted, bool Verified, string? Reason);
    private sealed record Listing(Guid Id, string Owner, string Workspace, string? Handle, string Product, string Resource, string Artifact,
        string Version, string Kind, int Revision, string State, string Label, long Amount, DateTime Updated, bool Enrolling, bool Eligible,
        string? Reason, string? Rating);

    private sealed record Listed(string Owner, string Product, string Label, string Kind);

    private MarketplaceOptions Settings => market.Value is { CreatorMarketplace: true, Enabled: true } options
        ? options : throw Denied();

    protected override async Task<bool> IndependentAsync(string? scopeId, string actor, CancellationToken ct)
    {
        if (scopeId == "policy") return true;
        if (string.IsNullOrEmpty(scopeId)) return false;
        var parts = scopeId.Split('|');
        return parts[0] != actor && (parts.Length == 1 || parts.Length == 2 &&
            !await db.Members.AnyAsync(m => m.AccountId == actor && m.WorkspaceId == parts[1],ct));
    }

    private Task<CreatorPolicy> Policy(CancellationToken ct) => db.Database.SqlQuery<CreatorPolicy>($"""
        SELECT basis_points AS "BasisPoints", minimum_cents AS "MinimumCents", maximum_cents AS "MaximumCents",
            payout_cents AS "PayoutCents", hold_days AS "HoldDays", refund_days AS "RefundDays", revision AS "Revision"
        FROM market_creator_policy WHERE singleton
        """).SingleAsync(ct);

    protected override async Task<List<AdminItem>> TargetsAsync(string query, CancellationToken ct)
    {
        var options = Settings;
        var rows = new List<AdminItem>();
        if (query is "" or "policy")
        {
            var policy = await Policy(ct);
            rows.Add(Row("policy",CatalogProposal.Digest(policy),"Policy","Future orders",$"Revision {policy.Revision}",
                $"Commission {policy.BasisPoints} basis points · USD {policy.MinimumCents}–{policy.MaximumCents} cents · " +
                $"Transfer at {policy.PayoutCents} cents after {policy.HoldDays} days · Refund window {policy.RefundDays} days",
                ["commission","minimum","maximum","threshold","hold","window"]) with { ScopeId = "policy" });
        }
        var applications = await db.Database.SqlQuery<Applicant>($"""
            SELECT a.account_id AS "Account",(SELECT w."Slug" FROM "WorkspaceMembers" m JOIN "Workspaces" w ON w."Id"=m."WorkspaceId"
                WHERE m."AccountId"=a.account_id AND w."Kind"='Personal') AS "Handle",a.status AS "Status",CASE WHEN EXISTS (
                SELECT FROM market_seller_consents c JOIN market_creator_policy p ON p.singleton
                WHERE c.account_id=a.account_id AND c.terms=a.terms AND c.terms_url=a.terms_url
                    AND c.policy->>'revision'=p.revision::text) THEN a.terms ELSE '' END AS "Terms",a.terms_url AS "Url",
                a.description AS "Description",a.revision AS "Revision",a.submitted_at AS "Submitted",
                u."EmailVerified" AS "Verified",a.reason AS "Reason"
            FROM market_seller_applications a JOIN "Accounts" u ON u."Id"=a.account_id AND u."DeletedAt" IS NULL
            WHERE {query}='' OR a.account_id={query} OR 'seller-'||a.account_id={query}
            ORDER BY (a.status='pending') DESC,a.updated_at,a.account_id LIMIT 200
            """).ToListAsync(ct);
        foreach (var a in applications)
        {
            var current = a.Verified && a.Terms == options.CreatorTerms && a.Url == options.CreatorTermsUrl;
            string[] actions = a.Status switch
            {
                "pending" when current => ["admit","decline"],
                "pending" => ["decline"],
                "approved" => ["suspend"],
                "suspended" => ["reinstate"],
                _ => []
            };
            rows.Add(Row("seller-"+a.Account,CatalogProposal.Digest(a),"Seller","@"+a.Handle,a.Status,
                $"{a.Account} · {a.Submitted:O} · US adult and rights attested · Agreement {a.Terms}" +
                (current ? "" : " · Verification or terms out of date") + $" · {a.Description} {a.Reason}",
                actions) with { ScopeId = a.Account });
        }
        var listings = await db.Database.SqlQuery<Listing>($"""
            SELECT l.id AS "Id",l.owner_id AS "Owner",l.workspace_id AS "Workspace",
                (SELECT w."Slug" FROM "Workspaces" w WHERE w."Id"=l.workspace_id) AS "Handle",l.product AS "Product",
                l.resource AS "Resource",l.artifact_type AS "Artifact",l.version AS "Version",l.kind AS "Kind",
                l.revision AS "Revision",l.state AS "State",r.label AS "Label",r.amount AS "Amount",
                l.updated_at AS "Updated",l.reason AS "Reason",r.evidence->>'rating' AS "Rating",s.stripe_id IS NULL AS "Enrolling",
                (a.status='approved' AND a.terms={options.CreatorTerms} AND a.terms_url={options.CreatorTermsUrl}
                   AND EXISTS (SELECT FROM market_seller_consents c JOIN market_creator_policy p ON p.singleton
                     WHERE c.account_id=a.account_id AND c.terms=a.terms AND c.terms_url=a.terms_url
                     AND c.policy->>'revision'=p.revision::text)
                   AND u."EmailVerified" AND NOT s.suspended AND s.country='US' AND s.stripe_id IS NOT NULL) AS "Eligible"
            FROM market_listings l JOIN market_revisions r ON r.listing=l.id AND r.revision=l.revision
            JOIN market_seller_applications a ON a.account_id=l.owner_id
            LEFT JOIN market_sellers s ON s.owner_id=l.owner_id
            JOIN "Accounts" u ON u."Id"=l.owner_id AND u."DeletedAt" IS NULL
            WHERE {query}='' OR l.owner_id={query} OR l.resource={query} OR l.id::text={query} OR 'offer-'||l.id::text={query}
               OR 'listing-'||replace(l.id::text,'-','')={query}
            ORDER BY (l.state='pending') DESC,l.updated_at,l.id LIMIT 200
            """).ToListAsync(ct);
        foreach (var l in listings)
        {
            var eligible = l.Eligible && options.CreatorProducts.Contains(l.Product);
            string[] actions = l.State switch
            {
                "pending" when eligible => ["accept","return"],
                "pending" => ["return"],
                "active" or "paused" => ["restrict"],
                "suspended" when eligible => ["restore"],
                _ => []
            };
            rows.Add(Row("offer-"+l.Id,CatalogProposal.Digest(l),"Listing",$"{l.Label} · {l.Kind} · @{l.Handle}",l.State,
                $"@{l.Handle} · {l.Product} · {l.Artifact} · {l.Label} · {l.Kind} USD {l.Amount} cents · {l.Resource} · " +
                (l.Rating is null ? "" : $"Rated {l.Rating} · ") +
                (Page(l) is { } page ? page + " · " : "") +
                $"Version {l.Version} · #{l.Revision} · Seller {l.Owner} · Workspace {l.Workspace} {l.Reason}" +
                (l.Enrolling ? " · Awaiting payout enrollment. Ask the seller to set up payouts in Accounts before approval." : ""),
                actions) with { ScopeId = l.Owner+"|"+l.Workspace });
        }
        return rows;
    }

    /// <summary>Where the reviewer sees the title: once the creator has published it, with what is free of it.</summary>
    private string? Page(Listing listing)
    {
        var path = listing.Artifact switch
        {
            "game" => "games", "story" => "stories", "track" => "music", "image" => "graphics", "poem" => "poetry", _ => null
        };
        return path != null && listing.Resource.StartsWith("title-",StringComparison.Ordinal) &&
            Guid.TryParseExact(listing.Resource.AsSpan(6),"N",out var title) &&
            AppOptions.Link(app.Value.ProductLinks.GetValueOrDefault(listing.Product)?.AppUrl) is { } origin
            ? new Uri(new Uri(origin),$"/{path}/{title:D}").AbsoluteUri : null;
    }

    private CreatorPolicy Edit(CreatorPolicy policy, string action, string? value)
    {
        if (!int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out var n)) throw Invalid();
        var next = action switch
        {
            "commission" => policy with { BasisPoints=n },
            "minimum" => policy with { MinimumCents=n },
            "maximum" => policy with { MaximumCents=n },
            "threshold" => policy with { PayoutCents=n },
            "hold" => policy with { HoldDays=n },
            "window" => policy with { RefundDays=n },
            _ => throw Invalid()
        };
        if (next == policy || next.BasisPoints is < 0 or > 5000 || next.MinimumCents < 50 ||
            next.MaximumCents > 999999 || next.MinimumCents > next.MaximumCents ||
            next.PayoutCents is < 0 or > 1000000 || next.RefundDays < 0 || next.HoldDays < next.RefundDays ||
            next.HoldDays > 90 || !Settings.Permits("US","usd",next.HoldDays)) throw Invalid();
        return next;
    }

    protected override async Task<AdminItem> VerifyAsync(string target, string action, string? value,
        string[] staffIds, CancellationToken ct)
    {
        if (target == "policy")
        {
            await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM market_creator_policy WHERE singleton FOR UPDATE",ct);
            Edit(await Policy(ct),action,value);
        }
        else if (target.StartsWith("seller-",StringComparison.Ordinal))
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM market_seller_applications WHERE account_id={target.Substring(7)} FOR UPDATE",ct);
        else if (target.StartsWith("offer-",StringComparison.Ordinal) && Guid.TryParse(target.AsSpan(6),out var listing))
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM market_listings WHERE id={listing} FOR UPDATE",ct);
        else throw Invalid();
        var item = (await TargetsAsync(target,ct)).SingleOrDefault(x => x.Id == target) ?? throw Stale();
        foreach (var actor in staffIds)
            if (!await IndependentAsync(item.ScopeId,actor,ct)) throw Denied();
        return item;
    }

    protected override async Task ApplyAsync(StaffDecision request, string approver, CancellationToken ct)
    {
        int affected;
        if (request.Target == "policy")
        {
            var p = Edit(await Policy(ct),request.Action,request.Value);
            affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE market_creator_policy SET revision=revision+1,basis_points={p.BasisPoints},
                  minimum_cents={p.MinimumCents},maximum_cents={p.MaximumCents},payout_cents={p.PayoutCents},
                  hold_days={p.HoldDays},refund_days={p.RefundDays} WHERE singleton AND revision={p.Revision}
                """,ct);
        }
        else if (request.Target.StartsWith("seller-",StringComparison.Ordinal))
        {
            var status = request.Action switch
            {
                "admit" or "reinstate" => "approved", "suspend" => "suspended", "decline" => "declined", _ => throw Invalid()
            };
            affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE market_seller_applications SET status={status},reason={request.Value},revision=revision+1,updated_at=now()
                WHERE account_id={request.ScopeId}
                """,ct);
            var (subject, text) = request.Action switch
            {
                "admit" => ("You can sell your work", "Your seller application was approved. Set up your payouts next. New listings go on sale once they are reviewed."),
                "reinstate" => ("You can sell your work again", null),
                "suspend" => ("Your sales are paused", request.Value),
                _ => ("Your seller application needs changes", request.Value + "\n\nYou can change it and apply again.")
            };
            if (affected == 1)
                await notices.TellAsync(request.Id,request.ScopeId!,null,subject,text,"Open your seller settings",MarketplaceNotices.Selling,ct);
        }
        else
        {
            var state = request.Action switch
            {
                "accept" or "restore" => "active", "return" => "rejected", "restrict" => "suspended", _ => throw Invalid()
            };
            var id = Guid.Parse(request.Target.AsSpan(6));
            affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE market_listings SET state={state},reason={request.Value},updated_at=now(),
                  approved_revision=CASE WHEN {state}='active' THEN revision ELSE approved_revision END WHERE id={id}
                """,ct);
            var listing = await db.Database.SqlQuery<Listed>($"""
                SELECT l.owner_id AS "Owner",l.product AS "Product",r.label AS "Label",l.kind AS "Kind"
                FROM market_listings l JOIN market_revisions r ON r.listing=l.id AND r.revision=l.revision WHERE l.id={id}
                """).SingleAsync(ct);
            var what = listing.Kind == "tip" ? $"Tips for “{listing.Label}”" : $"“{listing.Label}”";
            await notices.TellAsync(request.Id,listing.Owner,listing.Product,request.Action switch
            {
                "accept" => what + (listing.Kind == "tip" ? " are approved" : " is approved for sale"),
                "restore" => what + (listing.Kind == "tip" ? " are approved again" : " is approved for sale again"),
                "return" => what + (listing.Kind == "tip" ? " need changes" : " needs changes before it can be sold"),
                _ => what + (listing.Kind == "tip" ? " are paused" : " was taken off sale")
            },state != "active" ? request.Value : listing.Kind == "tip" ? "People can leave one now." :
                "People can buy it now. If this was a new release of a title you already sell, publish that release in your studio first.",
                "Open your seller settings",MarketplaceNotices.Selling,ct);
        }
        if (affected != 1) throw Stale();
    }
}
