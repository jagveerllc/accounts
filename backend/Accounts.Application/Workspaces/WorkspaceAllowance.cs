using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.ClaimSync;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Workspaces;

/// <summary>
/// How many workspaces one person can be in, and how many Teams they can create. The caller locks the account
/// (<see cref="IAccountsDbContext.LockAccountAsync"/>) before it reads anything, so that each change counts those before it.
/// </summary>
public static class WorkspaceAllowance
{
    /// <summary>New Teams a person creates in <see cref="TeamsPeriod"/>, deleted ones included: each keeps its handle for good.</summary>
    public const int MaxNewTeams = 10;

    public static readonly TimeSpan TeamsPeriod = TimeSpan.FromDays(30);

    /// <summary>
    /// Refuses another workspace to someone who is in as many as the apps get to know (<see cref="WorkspacesClaimBuilder"/>):
    /// one more would be missing from every app, or push another out.
    /// </summary>
    public static async Task EnsureRoomForWorkspaceAsync(this IAccountsDbContext db, string accountId, CancellationToken cancellationToken)
    {
        if (await db.Members.CountAsync(m => m.AccountId == accountId &&
                db.Workspaces.Any(w => w.Id == m.WorkspaceId && w.DeletedAt == null), cancellationToken) >= WorkspacesClaimBuilder.MaxWorkspaces)
            throw DomainException.Conflict("too-many-workspaces",
                $"You can be in {WorkspacesClaimBuilder.MaxWorkspaces} workspaces. Leave a team you no longer need first.");
    }

    public static async Task EnsureMayCreateTeamAsync(
        this IAccountsDbContext db, EntitlementService entitlements, string accountId, DateTime now, CancellationToken cancellationToken)
    {
        await db.EnsureRoomForWorkspaceAsync(accountId, cancellationToken);
        if (await db.IsUnlimitedAsync(accountId, cancellationToken))
            return;
        if (await db.FreeTeamsLimitAsync(entitlements, accountId, cancellationToken) is { } limit)
            throw DomainException.Conflict("too-many-free-teams",
                $"You can own {limit} teams on Free. Choose a plan for one of them, or delete one you no longer need first.");
        var since = now - TeamsPeriod;
        if (await db.WorkspaceActivities.CountAsync(a => a.ActorAccountId == accountId && a.At > since &&
                a.Action == WorkspaceActivity.WorkspaceCreated &&
                db.Workspaces.Any(w => w.Id == a.WorkspaceId && w.Kind == WorkspaceKind.Team), cancellationToken) >= MaxNewTeams)
            throw DomainException.TooMany("too-many-teams",
                $"You can create {MaxNewTeams} teams in {TeamsPeriod.Days} days. Try again later.");
    }

    /// <summary>
    /// Refuses to make someone an Owner of a Team on Free when they own as many as one person can. Teams that become Free
    /// later, because their plan ended, stay.
    /// </summary>
    public static async Task EnsureMayOwnAsync(
        this IAccountsDbContext db, EntitlementService entitlements, WorkspaceEntitlements team, string accountId,
        CancellationToken cancellationToken)
    {
        if (team.UsageTier != Tiers.Free)
            return;
        if (await db.FreeTeamsLimitAsync(entitlements, accountId, cancellationToken) is { } limit)
            throw DomainException.Conflict("too-many-free-teams",
                $"One person can own {limit} teams on Free. Choose a plan for this team first.");
    }

    /// <summary>The number of Teams on Free that one person can own (<see cref="CatalogTier.TeamsPerOwner"/>) when this person has that many, or null.</summary>
    private static async Task<int?> FreeTeamsLimitAsync(
        this IAccountsDbContext db, EntitlementService entitlements, string accountId, CancellationToken cancellationToken)
    {
        if (entitlements.Catalog.TierDefinitions[Tiers.Free].TeamsPerOwner is not { } limit)
            return null;
        var owned = await db.Workspaces.AsNoTracking().Include(w => w.Members)
            .Where(w => w.Kind == WorkspaceKind.Team && w.DeletedAt == null &&
                w.Members.Any(m => m.AccountId == accountId && m.Role == WorkspaceRole.Owner))
            .ToListAsync(cancellationToken);
        if (owned.Count < limit)
            return null;
        var plans = await entitlements.ForManyAsync(owned, cancellationToken);
        return plans.Values.Count(p => p.UsageTier == Tiers.Free) >= limit ? limit : null;
    }
}
