using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Domain.Commerce;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Commerce;

// The product service supplies the authenticated identity and immutable release, never a payout destination.
public sealed record ListingRequest(string Product, string Resource, string Kind, string AccountSub, string WorkspaceId,
    string Version, string? Action = null, string? Label = null, string? ArtifactType = null, long? Amount = null, int Revision = 0, int? PolicyRevision = null);
public sealed record WithdrawalRequest(string Product, string Resource, string Version, Guid Receipt);
public sealed record QuoteRequest(string Product, string Resource, string Version, string? AccountSub = null);
/// <param name="Shared">Another owner of the workspace sells this. Whoever asks can pause it and submit an update at the same price.</param>
public sealed record ListingView(string Id, string Product, string Resource, string Kind, string State, string Label,
    long Amount, string Currency, int Revision, string Version, string? Reason, long Fee, CreatorPolicy Policy, string? PublishIssue = null,
    bool Shared = false);

public sealed record MarketplacePrice(string Id, string Label, string Product, string Resource, string Kind, long Amount,
    string Currency, int Revision, long Fee, string? License = null, string? TermsVersion = null, string? ArtifactType = null);

public static class ListingRules
{
    public static void Validate(string? resource, string? version)
    {
        static bool Key(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);
        if (resource is not { Length: > 0 and <= 63 } || !Key(resource[0]) ||
            !resource.All(c => Key(c) || c is '-' or '_') ||
            version is not { Length: > 0 and <= 128 } || !version.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
            throw DomainException.Invalid("validation", "Supply a permanent resource key and a release identifier.");
    }

    public static async Task<string> RequireOwnerAsync(IAccountsDbContext db, ProductCatalog catalog,
        string product, string? subject, string? workspace, CancellationToken ct)
    {
        if (subject is not { Length: > 0 and <= 255 } || workspace is not { Length: > 0 and <= 32 })
            throw DomainException.Invalid("validation", "Supply a creator and workspace.");
        var member = await (from m in db.Members.AsNoTracking()
                            join a in db.Accounts on m.AccountId equals a.Id
                            join w in db.Workspaces on m.WorkspaceId equals w.Id
                            where a.Sub == subject && a.DeletedAt == null && a.EmailVerified &&
                                w.Id == workspace && w.DeletedAt == null
                            select m).SingleOrDefaultAsync(ct);
        if (member == null || (await InstanceMembership.LoadAsync(db, member.AccountId, [workspace], ct))
                .Role(catalog.Products[product], workspace, member.Role, member.JoinedAt) != WorkspaceRole.Owner)
            throw DomainException.Forbidden("creator-required", "A verified workspace owner must manage this listing.");
        return member.AccountId;
    }

    public static long Commission(this CreatorPolicy policy, long amount) => new FeeSchedule(policy.BasisPoints, 0).Fee(amount);

    public static bool Allows(this CreatorPolicy policy, long amount) =>
        amount >= policy.MinimumCents && amount <= policy.MaximumCents && policy.Commission(amount) < amount;

    public static DomainException Changed() =>
        DomainException.Conflict("offer-changed", "This offer changed. Refresh to review the current release and price.");

    public static string NextState(string state, ListingRequest request, bool sameRelease)
    {
        if (state == "suspended")
            throw DomainException.Forbidden("creator-approval-required", "Contact the operator about this suspended listing.");
        return request.Action switch
        {
            "submit" when state is "new" or "rejected" || !sameRelease => "pending",
            "publish" when state == "approved" && sameRelease => "active",
            "price" when state is "active" or "approved" or "paused" && sameRelease => state,
            "pause" when state == "active" => "paused",
            "resume" when state == "paused" && sameRelease => "active",
            _ => throw Changed()
        };
    }
}
