using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Domain.Commerce;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using Jagveer.Platform.Contracts.Accounts;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Commerce;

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

    /// <summary>
    /// An offer is on sale at once when a review approved exactly this, and waits for one otherwise. The state
    /// "active" doesn't promise a sale: a quote also needs the seller's payouts, and a product that delivers the work.
    /// </summary>
    public static string NextState(string state, string? action, bool approved)
    {
        if (state == "suspended")
            throw DomainException.Forbidden("creator-approval-required", "Contact the operator about this suspended listing.");
        return (state, action) switch
        {
            (_, "offer") => approved ? "active" : "pending",
            ("pending" or "active" or "paused" or "rejected", "price") => state,
            ("active", "pause") => "paused",
            _ => throw Changed()
        };
    }
}
