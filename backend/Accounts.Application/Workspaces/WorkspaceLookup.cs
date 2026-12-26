using Accounts.Application.Abstractions;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Workspaces;

public static class WorkspaceLookup
{
    /// <summary>
    /// Loads a workspace (with its members) by ID (<c>ws_...</c>) or slug, for one of its members. Deleted
    /// workspaces and workspaces the account isn't in are "not found".
    /// </summary>
    public static async Task<Workspace> GetForMemberAsync(
        this IAccountsDbContext db, string workspaceRef, string accountId, CancellationToken cancellationToken)
    {
        var workspace = await db.FindActiveAsync(workspaceRef, cancellationToken);
        if (workspace is null || workspace.FindMember(accountId) is null)
            throw Workspace.NotFound();
        return workspace;
    }

    public static async Task<Workspace?> FindActiveAsync(
        this IAccountsDbContext db, string workspaceRef, CancellationToken cancellationToken)
    {
        var key = (workspaceRef ?? string.Empty).Trim().ToLowerInvariant();
        var query = db.Workspaces.Include(w => w.Members).Where(w => w.DeletedAt == null);
        return Ids.IsValid(key, Ids.Workspace)
            ? await query.FirstOrDefaultAsync(w => w.Id == key, cancellationToken)
            : await query.FirstOrDefaultAsync(w => w.Slug == key, cancellationToken);
    }
}
