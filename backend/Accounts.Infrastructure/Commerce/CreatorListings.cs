using System.Text.Json;
using Accounts.Application.Commerce;
using Accounts.Domain.Common;
using Jagveer.Platform.Contracts.Accounts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Accounts.Infrastructure.Commerce;

public sealed partial class MarketStore
{
    private bool CreatorProduct(string product) => _policy.CreatorMarketplace && _policy.CreatorProducts.Contains(product);
    private bool LegacyResource(string product, string resource) =>
        _policy.Offers.Values.Any(o => o.Product == product && o.Resource == resource);

    /// <summary>Turning off the creator program must never make sold identifiers available for reassignment.</summary>
    public static async Task CheckLegacyResourcesAsync(DbContext db, MarketplaceOptions settings, CancellationToken ct)
    {
        var configured = settings.Offers.ToArray();
        if (configured.Length == 0) return;
        var products = configured.Select(kv => kv.Value.Product).ToArray();
        var resources = configured.Select(kv => kv.Value.Resource).ToArray();
        var ids = configured.Select(kv => kv.Key).ToArray();
        if (await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
              SELECT FROM unnest({products},{resources},{ids}) legacy(product,resource,offer)
              WHERE EXISTS (SELECT FROM market_resources r WHERE r.product=legacy.product AND r.resource=legacy.resource)
                OR EXISTS (SELECT FROM market_listings l WHERE 'listing-'||replace(l.id::text,'-','')=legacy.offer)
            ) AS "Value"
            """).SingleAsync(ct))
            throw new InvalidOperationException("A configured offer conflicts with a reserved creator listing or resource.");
    }

    private sealed record Listing(Guid Id, string Owner, string Workspace, string Artifact, string Version, int Revision,
        string State, string? Reason, string Label, long Amount, string? Rating, string? Approved, bool SameAsApproved);

    private static async Task<Listing?> ReadListing(NpgsqlConnection db, CommerceListingRequest request, CancellationToken ct)
    {
        await using var cmd = Sql(db, """
            SELECT l.id,l.owner_id,l.workspace_id,l.artifact_type,l.version,l.revision,l.state,l.reason,r.label,r.amount,
              r.evidence->>'rating',a.evidence->>'version',coalesce(a.evidence->>'version'=$4 AND a.label=$5 AND
                a.evidence->>'rating' IS NOT DISTINCT FROM $6,false)
            FROM market_listings l JOIN market_revisions r ON r.listing=l.id AND r.revision=l.revision
              LEFT JOIN market_revisions a ON a.listing=l.id AND a.revision=l.approved_revision
            WHERE l.product=$1 AND l.resource=$2 AND l.kind=$3 FOR UPDATE OF l
            """, request.Product, request.Resource, request.Kind, request.Version, request.Label?.Trim(), request.Rating);
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        return new(row.GetGuid(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4),
            row.GetInt32(5), row.GetString(6), row.IsDBNull(7) ? null : row.GetString(7), row.GetString(8), row.GetInt64(9),
            row.IsDBNull(10) ? null : row.GetString(10), row.IsDBNull(11) ? null : row.GetString(11), row.GetBoolean(12));
    }

    public async Task<CommerceListing> ListingAsync(string owner, CommerceListingRequest request, bool write, CancellationToken ct)
    {
        var product = request.Product;
        var resource = request.Resource;
        ListingRules.Validate(resource, request.Version);
        if (!CreatorProduct(product) || Suspended(product) || LegacyResource(product, resource))
            throw DomainException.Conflict("sales-closed", "This resource is unavailable for creator listings.");
        if (request.Kind is not ("sale" or "tip"))
            throw DomainException.Invalid("validation", "Choose a one-time sale or an optional tip.");

        // A workspace can have several owners, but its work only ever pays the one who put it up for sale.
        var seller = (string?)await Query("SELECT owner_id FROM market_listings WHERE product=$1 AND resource=$2 AND kind=$3",
            ct, product, resource, request.Kind) ?? owner;
        if (write && request.Action != "pause" && !await SellerApprovedAsync(seller, ct))
            throw DomainException.Forbidden("creator-approval-required", "Confirm your seller approval and current terms.");
        var policy = await CreatorPolicyAsync(ct);
        await using var db = await Open(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        var prior = await ReadListing(db, request, ct);
        if (prior != null && (prior.Owner != seller || prior.Workspace != request.WorkspaceId ||
            seller != owner && write && request.Action != "pause" && !(request.Action == "offer" && request.Amount == prior.Amount)))
            throw DomainException.Forbidden("invalid-seller",
                "Another owner of this workspace sells this. Only they can change its price. You can pause it, or offer it at the same price.");
        var state = prior?.State ?? "new";
        var revision = prior?.Revision ?? 0;
        var label = prior?.Label ?? "";
        var amount = prior?.Amount ?? 0;
        var version = prior?.Version ?? request.Version;
        var rating = prior?.Rating;
        var id = prior?.Id ?? Guid.Empty;
        if (write)
        {
            if (request.Revision != revision || request.Action != "pause" && request.PolicyRevision != policy.Revision)
                throw ListingRules.Changed();
            // Retention may have removed the release. A pause can use the listing's
            // immutable type, but any new sale still needs its own classification.
            if (prior != null && request.Action == "pause" && request.ArtifactType == null)
                request = request with { ArtifactType = prior.Artifact };
            // What the app no longer sells can still be paused.
            if (prior != null && prior.Artifact != request.ArtifactType || request.Action != "pause" &&
                catalog?.FindProduct(product)?.Marketplace?.Find(request.ArtifactType) == null)
                throw DomainException.Invalid("validation", "Give a type of work that the app sells. It can't change later.");
            state = ListingRules.NextState(state, request.Action, prior?.SameAsApproved == true);
            if (request.Action == "offer")
            {
                label = request.Label?.Trim() ?? "";
                if (label.Length is < 1 or > 120 || label.Any(char.IsControl))
                    throw DomainException.Invalid("validation", "Use a name of 1 to 120 characters.");
                if (request.Rating is not (null or "general" or "mature"))
                    throw DomainException.Invalid("validation", "Give the content rating as general or mature.");
                (version, rating) = (request.Version, request.Rating);
            }
            if (request.Action != "pause") amount = request.Amount ?? 0;
            if (request.Action != "pause" && !policy.Allows(amount))
                throw DomainException.Invalid("validation",
                    $"Choose a price from {policy.MinimumCents} to {policy.MaximumCents} USD cents with positive proceeds.");

            // Hold the identity and agreement through the write. A seller may stop sales even during a restriction.
            await using var authorized = Sql(db, """
                SELECT a."Id" FROM "Accounts" a
                JOIN "WorkspaceMembers" m ON m."AccountId"=a."Id" AND m."Role"='Owner'
                JOIN "Workspaces" w ON w."Id"=m."WorkspaceId" AND w."DeletedAt" IS NULL
                JOIN market_seller_applications s ON s.account_id=$8
                JOIN market_creator_policy p ON p.singleton
                WHERE a."Id"=$1 AND a."Sub"=$2 AND a."DeletedAt" IS NULL AND a."EmailVerified" AND w."Id"=$3
                  AND p.revision=$4 AND ($5 OR (s.status='approved' AND s.terms=$6 AND s.terms_url=$7 AND EXISTS (
                    SELECT FROM market_seller_consents c WHERE c.account_id=s.account_id AND c.terms=s.terms
                      AND c.terms_url=s.terms_url AND c.policy->>'revision'=p.revision::text)))
                FOR SHARE
                """, owner, request.AccountSub, request.WorkspaceId, policy.Revision, request.Action == "pause",
                _policy.CreatorTerms, _policy.CreatorTermsUrl, seller);
            if (await authorized.ExecuteScalarAsync(ct) == null)
                throw DomainException.Forbidden("creator-approval-required", "Confirm your seller approval and current terms.");
            if (prior == null)
            {
                id = Guid.NewGuid();
                await using var reserve = Sql(db, """
                    INSERT INTO market_resources(product,resource,owner_id,workspace_id,artifact_type)
                    SELECT $1,$2,$3,$4,$5 WHERE NOT EXISTS (
                      SELECT FROM market_orders WHERE product=$1 AND resource=$2 AND NOT terms ? 'creator')
                    ON CONFLICT(product,resource) DO UPDATE SET resource=excluded.resource
                    WHERE market_resources.owner_id=$3 AND market_resources.workspace_id=$4
                      AND market_resources.artifact_type=$5 RETURNING resource
                    """, product, resource, owner, request.WorkspaceId, request.ArtifactType);
                if (await reserve.ExecuteScalarAsync(ct) == null)
                    throw DomainException.Conflict("seller-conflict", "This resource already has a different binding.");
            }

            revision++;
            await using var save = Sql(db, """
                INSERT INTO market_listings(id,product,resource,owner_id,workspace_id,artifact_type,version,kind,revision,state)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)
                ON CONFLICT(product,resource,kind) DO UPDATE SET revision=$9,state=$10,version=$7,reason=NULL,updated_at=now()
                WHERE market_listings.id=$1 AND market_listings.revision=$9-1 RETURNING id
                """, id, product, resource, seller, request.WorkspaceId, request.ArtifactType, version,
                request.Kind, revision, state);
            if (await save.ExecuteScalarAsync(ct) == null) throw ListingRules.Changed();

            var evidence = JsonSerializer.Serialize(new
            {
                request.Action, request.ArtifactType, version, rating, request.WorkspaceId, policy, state, terms = _policy.CreatorTerms
            }, Json);
            await using var snapshot = Sql(db, """
                WITH recorded AS (
                  INSERT INTO market_revisions(listing,revision,label,amount,evidence) VALUES ($1,$2,$3,$4,$5::jsonb)
                  RETURNING listing,revision)
                INSERT INTO market_audit(actor,action,reference,note)
                  SELECT $6,$7,listing::text,revision::text FROM recorded
                """, id, revision, label, amount, evidence, owner, "listing-" + request.Action);
            await snapshot.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new(id == Guid.Empty ? "" : OfferId(id), product, resource, request.Kind, state, label, amount, "usd",
            revision, version, write ? null : prior?.Reason, policy.Commission(amount), policy, Shared: seller != owner,
            Approved: prior?.Approved);
    }

    /// <summary>Whether this person is the one whom a creator's work or its tips pay.</summary>
    public async Task<bool> SellsAsync(string product, string resource, string subject, CancellationToken ct) =>
        await Query("""
            SELECT EXISTS(SELECT FROM market_listings l JOIN "Accounts" a ON a."Id"=l.owner_id
              WHERE l.product=$1 AND l.resource=$2 AND a."Sub"=$3)
            """, ct, product, resource, subject) is true;

    // The publishing service knows when it can no longer deliver this release. A stale notice cannot pause a newer one.
    public async Task WithdrawListingsAsync(string product, string resource, string version, Guid receipt, CancellationToken ct)
    {
        ListingRules.Validate(resource, version);
        if (receipt == Guid.Empty) throw DomainException.Invalid("validation","Supply a stable withdrawal receipt.");
        if (!CreatorProduct(product))
            throw DomainException.Conflict("sales-closed", "This product is unavailable for creator listings.");
        await using var db = await Open(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        // A new price or offer may be committing its revision while we wait.
        // Read that revision in the next statement's fresh READ COMMITTED snapshot.
        await using var fence = Sql(db, """
            SELECT id FROM market_listings WHERE product=$1 AND resource=$2 AND version=$3
            ORDER BY id FOR UPDATE
            """, product, resource, version);
        await fence.ExecuteNonQueryAsync(ct);
        await using var withdraw = Sql(db, """
            -- Serialize retries of the same notice. Fence any offer already in flight, including one whose
            -- response was lost. What waited for a review no longer does.
            WITH notice AS (
              INSERT INTO market_audit(actor,action,reference,note)
              VALUES($1,'creator-withdrawal',$1||':'||$2||':'||$3||':'||$4,$2)
              ON CONFLICT DO NOTHING RETURNING seq
            ), paused AS (
              UPDATE market_listings SET state='paused',updated_at=now(),revision=revision+1
              WHERE product=$1 AND resource=$2 AND version=$3 AND state IN ('pending','active','paused')
                AND EXISTS (SELECT FROM notice)
              RETURNING id,revision,state),
            recorded AS (
              INSERT INTO market_revisions(listing,revision,label,amount,evidence)
              SELECT p.id,p.revision,r.label,r.amount,r.evidence || jsonb_build_object('action','withdraw','state',p.state)
              FROM paused p JOIN market_revisions r ON p.id=r.listing AND p.revision=r.revision+1
              RETURNING listing,revision),
            audited AS (
              INSERT INTO market_audit(actor,action,reference,note)
                SELECT $1,'listing-withdraw',listing::text,revision::text FROM recorded
              RETURNING seq)
            SELECT (SELECT count(*) FROM paused)=(SELECT count(*) FROM audited)
            """, product, resource, version, receipt.ToString("N"));
        if (await withdraw.ExecuteScalarAsync(ct) is not true) throw ListingRules.Changed();
        await tx.CommitAsync(ct);
    }
}
