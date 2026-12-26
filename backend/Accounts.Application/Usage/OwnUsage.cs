using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Usage;

/// <summary>
/// A Team without a paid plan has no included usage, so that creating teams can't multiply it. Its members use their own
/// there: once the team's credit can't cover something, it is reserved, charged and recorded in the Personal workspace of
/// the member who asked for it, within that workspace's included usage.
/// </summary>
internal static class OwnUsage
{
    public static bool Applies(WorkspaceKind kind, WorkspaceEntitlements entitlements) =>
        kind == WorkspaceKind.Team && entitlements is { UsageTier: Tiers.Free, IncludedUsageMicros: 0 };

    public static IQueryable<Workspace> PersonalOf(IAccountsDbContext db, string accountId) =>
        db.Workspaces.AsNoTracking().Include(w => w.Members).Where(w =>
            w.Kind == WorkspaceKind.Personal && w.DeletedAt == null && w.Members.Any(m => m.AccountId == accountId));
}
