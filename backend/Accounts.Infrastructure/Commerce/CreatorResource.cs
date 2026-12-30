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

/// <summary>Who may sell and gets paid, what is on sale and at which price, and the terms for all of it.</summary>
public sealed class CreatorResource(AccountsDbContext db, IOptions<AdministrationOptions> administration, TimeProvider clock,
    IOptions<MarketplaceOptions> market, IOptions<AppOptions> app, MarketplaceNotices notices, CreatorPayoutChecks payouts)
    : ReviewedResource(db, administration, clock, Definition)
{
    internal static AdminAction Response(string id, string label, string? kind = null) =>
        new(id,label,"They get your message by email. The reason stays here.",RequiresReason: false,
            Fields: [new("response","Message to seller","text",true,240)], Kind: kind);

    private static AdminField Number(string id, string label) => new(id,label,"text",false,7);

    public static AdminResource Definition { get; } = Define("creators",AdminGroups.Creators,"Sellers and listings",
        "Who may sell and gets paid, what is for sale and at which price. Search by account, title reference or listing ID.",
        [new("target","Name"), new("kind","Type"), new("price","Price"), new("owed","Not paid out yet"), new("seller","Seller"), new("state","Status"),
            new("page","Page","link"), new("details","Details")],
        [new("review","To review",Queue: true), new("sellers","Sellers"), new("listings","Listings"), new("policy","Fees and limits")],
        new("admit","Approve seller","They can set up their payouts next, and offer their work for review.",RequiresReason: false,Kind: "approve"),
        Response("decline","Return application","reject"), Response("suspend","Suspend new sales","remove"),
        new("reinstate","Reinstate seller","They can sell again."),
        Response("withhold","Hold payouts","remove"),
        new("payout","Resume payouts","They get their shares again as they become due, and can sell.",RequiresReason: false),
        new("accept","Approve listing","It goes on sale at once, at this price.",RequiresReason: false,Kind: "approve"),
        Response("return","Return listing","reject"), Response("restrict","Stop listing","remove"),
        new("restore","Restore listing","It goes on sale again, at its last price."),
        new("terms","Change fees and limits","For future orders. Fill in what changes. Sellers accept the new terms before they sell again.",RequiresReason: false,
            Fields: [Number("commission","Commission in basis points, 0 to 5000"), Number("minimum","Lowest price in US cents, 50 or more"),
                Number("maximum","Highest price in US cents, up to 999999"), Number("threshold","Smallest payout in US cents, 0 to 1000000"),
                Number("hold","Days before a share is sent, up to 90"), Number("window","Days to ask for a refund, no more than those before")]));

    private const string Waiting = "To review";
    private const string OnSale = "On sale";
    private const string MaySell = "Can sell";

    protected override string ViewOf(AdminItem target) => target.Values["state"] == Waiting ? "review" :
        target.Id == "policy" ? "policy" : target.Id.StartsWith("seller-",StringComparison.Ordinal) ? "sellers" : "listings";

    private sealed record Applicant(string Account, string? Handle, string Status, string Terms, string Url, string Description,
        int Revision, DateTime Submitted, bool Verified, string? Reason, bool Paid, bool Held, long Owed);
    private sealed record Listing(Guid Id, string Owner, string Workspace, string? Handle, string Product, string Resource, string Artifact,
        string Version, string Kind, int Revision, string State, string Label, long Amount, DateTime Updated, bool Enrolling, bool Eligible,
        string? Reason, string? Rating, long? Before);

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
            var state = options.MatchesAgreement(policy) ? $"Revision {policy.Revision}" : "Checkout paused. Check the seller agreement.";
            rows.Add(Row("policy",CatalogProposal.Digest(policy),"Terms","Fees and limits of future orders",state,
                $"Commission {(policy.BasisPoints / 100m).ToString(CultureInfo.InvariantCulture)}% · Prices from {Usd(policy.MinimumCents)} to {Usd(policy.MaximumCents)} · " +
                $"Payout from {Usd(policy.PayoutCents)} after {policy.HoldDays} days · Refund window {policy.RefundDays} days",
                options.ExpectedCreatorPolicy == null ? ["terms"] : []) with { ScopeId = "policy" });
        }
        var applications = await db.Database.SqlQuery<Applicant>($"""
            SELECT a.account_id AS "Account",(SELECT w."Slug" FROM "WorkspaceMembers" m JOIN "Workspaces" w ON w."Id"=m."WorkspaceId"
                WHERE m."AccountId"=a.account_id AND w."Kind"='Personal') AS "Handle",a.status AS "Status",CASE WHEN EXISTS (
                SELECT FROM market_seller_consents c JOIN market_creator_policy p ON p.singleton
                WHERE c.account_id=a.account_id AND c.terms=a.terms AND c.terms_url=a.terms_url
                    AND c.policy->>'revision'=p.revision::text) THEN a.terms ELSE '' END AS "Terms",a.terms_url AS "Url",
                a.description AS "Description",a.revision AS "Revision",a.submitted_at AS "Submitted",
                u."EmailVerified" AS "Verified",a.reason AS "Reason",s.stripe_id IS NOT NULL AS "Paid",coalesce(s.suspended,false) AS "Held",coalesce((
                    SELECT sum(p.payable-p.transferred-p.written_off) FROM market_orders o JOIN market_payments p ON p.order_id=o.id
                    WHERE o.seller=a.account_id AND o.terms ? 'creator' AND p.currency='usd' AND NOT p.pending
                      AND p.payable>p.transferred+p.written_off),0)::bigint AS "Owed"
            FROM market_seller_applications a JOIN "Accounts" u ON u."Id"=a.account_id AND u."DeletedAt" IS NULL
            LEFT JOIN market_sellers s ON s.owner_id=a.account_id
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
            // Apart from suspending sales: a seller who leaves in good standing still gets what they earned.
            if (a.Paid) actions = [.. actions,a.Held ? "payout" : "withhold"];
            rows.Add(Row("seller-"+a.Account,CatalogProposal.Digest(a with { Owed = 0 }),"Seller","@"+a.Handle,a.Status switch
                {
                    "approved" when a.Held => "Payouts on hold, can’t sell", "suspended" when a.Held => "Suspended, payouts on hold",
                    "pending" => current ? Waiting : "Waiting for the applicant: their email isn’t verified or the terms have changed",
                    "approved" => MaySell, "suspended" => "Suspended", _ => "Returned"
                },
                a.Description + (string.IsNullOrEmpty(a.Reason) ? "" : $"\nTold them: {a.Reason}") +
                $"\nApplied {a.Submitted:O} as a US adult who owns the rights · Agreement {a.Terms} · {a.Account}",
                actions,("owed",a.Paid ? Usd(a.Owed) : "")) with { ScopeId = a.Account });
        }
        var listings = await db.Database.SqlQuery<Listing>($"""
            SELECT l.id AS "Id",l.owner_id AS "Owner",l.workspace_id AS "Workspace",
                (SELECT w."Slug" FROM "Workspaces" w WHERE w."Id"=l.workspace_id) AS "Handle",l.product AS "Product",
                l.resource AS "Resource",l.artifact_type AS "Artifact",l.version AS "Version",l.kind AS "Kind",
                l.revision AS "Revision",l.state AS "State",r.label AS "Label",r.amount AS "Amount",
                l.updated_at AS "Updated",l.reason AS "Reason",r.evidence->>'rating' AS "Rating",s.stripe_id IS NULL AS "Enrolling",
                CASE WHEN l.approved_revision<>l.revision THEN (SELECT b.amount FROM market_revisions b
                    WHERE b.listing=l.id AND b.revision=l.approved_revision) END AS "Before",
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
            var type = char.ToUpperInvariant(l.Artifact[0]) + l.Artifact[1..];
            rows.Add(Row("offer-"+l.Id,CatalogProposal.Digest(l),l.Kind == "tip" ? "Tips for a " + l.Artifact : type,l.Label,l.State switch
                {
                    "pending" => eligible ? Waiting : l.Enrolling ? "Waiting for the seller to set up their payouts" : NotReady,
                    "active" => eligible ? OnSale : "Approved, but not on sale. " + NotReady,
                    "paused" => "Paused by the seller", "suspended" => "Stopped", _ => "Returned"
                },
                (string.IsNullOrEmpty(l.Reason) ? "" : $"Told them: {l.Reason}\n") + (l.Rating is null ? "" : $"Rated {l.Rating} · ") +
                $"Version {l.Version} · Offer {l.Revision} · {l.Product} · {l.Resource} · Seller {l.Owner} · Workspace {l.Workspace}",
                actions,("price",Usd(l.Amount) + (l.Before is { } before && before != l.Amount ? $" (approved before at {Usd(before)})" : "")),
                ("seller","@"+l.Handle),("page",Page(l) ?? "")) with { ScopeId = l.Owner+"|"+l.Workspace });
        }
        return rows;
    }

    private const string NotReady = "The seller can’t sell right now";

    /// <summary>
    /// Whether people can really buy it. Stripe alone knows if a seller finished their payouts, so what it says stands here and
    /// never in the way of a decision.
    /// </summary>
    protected override async Task AddAsync(IReadOnlyList<AdminItem> page, CancellationToken ct)
    {
        var selling = page.Where(i => i.Values["state"] is OnSale or MaySell || i.Values["state"] == Waiting && i.Id.StartsWith("offer-",StringComparison.Ordinal))
            .Select(i => (Item: i, Owner: i.ScopeId!.Split('|')[0])).ToArray();
        if (selling.Length == 0) return;
        var owners = selling.Select(s => s.Owner).Distinct().ToArray();
        var sellers = await db.Database.SqlQuery<Payee>($"""
            SELECT owner_id AS "Owner",stripe_id AS "Stripe" FROM market_sellers WHERE owner_id=ANY({owners}) AND stripe_id IS NOT NULL
            """).ToDictionaryAsync(s => s.Owner,s => s.Stripe,ct);
        var ready = await payouts.ReadAsync(sellers.Values,Settings,(await Policy(ct)).HoldDays,ct,recent: true);
        foreach (var (item,owner) in selling)
        {
            var listing = item.Values["state"] != MaySell;
            var note = !sellers.TryGetValue(owner,out var account) ? "Payouts not set up yet." :
                !ready.TryGetValue(account,out var paid) ? "Couldn’t check their payouts at Stripe." :
                paid ? "" : "Payouts not finished at Stripe." + (listing ? " Nobody can buy it yet." : "");
            if (note != "") item.Values["state"] = item.Values["state"] == OnSale ? "Approved. " + note : item.Values["state"] + ". " + note;
        }
    }

    private sealed record Payee(string Owner, string Stripe);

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
        if (Settings.ExpectedCreatorPolicy != null) throw Denied();
        var next = policy;
        foreach (var change in action == "terms" && value != null ? value.Split(' ',StringSplitOptions.RemoveEmptyEntries) : throw Invalid())
        {
            if (change.Split('=') is not [var field,var text] || !int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var n)) throw Invalid();
            next = field switch
            {
                "commission" => next with { BasisPoints=n },
                "minimum" => next with { MinimumCents=n },
                "maximum" => next with { MaximumCents=n },
                "threshold" => next with { PayoutCents=n },
                "hold" => next with { HoldDays=n },
                "window" => next with { RefundDays=n },
                _ => throw Invalid()
            };
        }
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
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT 1 FROM market_seller_applications WHERE account_id={target.Substring(7)} FOR UPDATE;
                SELECT 1 FROM market_sellers WHERE owner_id={target.Substring(7)} FOR UPDATE
                """,ct);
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
        else if (request.Action is "withhold" or "payout")
        {
            var held = request.Action == "withhold";
            affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE market_sellers SET suspended={held} WHERE owner_id={request.ScopeId} AND suspended<>{held}
                """,ct);
            // A share that waited is looked at again within the hour.
            if (affected == 1)
                await notices.TellAsync(request.Id,request.ScopeId!,null,held ? "Your payouts are on hold" : "Your payouts continue",
                    held ? request.Value + "\n\nWhat you earned stays recorded, and nothing new can be sold in the meantime." : null,
                    "Open your seller settings",MarketplaceNotices.Selling,ct);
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
            },state != "active" ? request.Value : listing.Kind == "tip" ? "People can leave one as soon as your payouts are set up." :
                "People can buy it as soon as your payouts are set up. If this was a new release of a title you already sell, publish that release in your studio first.",
                "Open your seller settings",MarketplaceNotices.Selling,ct);
        }
        if (affected != 1) throw Stale();
    }
}
