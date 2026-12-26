using Accounts.Domain.Workspaces;

namespace Accounts.Application.Workspaces;

/// <summary>What the caller may do in a workspace, so the account center only offers allowed actions.</summary>
/// <param name="CanManageMembers">Members, roles, invitations and invite links (a Team's Owners and Admins).</param>
/// <param name="CanManageEmailDomains">The Team's allowed email domains (its Owners).</param>
public sealed record WorkspacePermissions(
    bool CanRename,
    bool CanManageMembers,
    bool CanDelete,
    bool CanTransferOwnership,
    bool CanLeave,
    bool CanManageEmailDomains = false);

/// <param name="MemberCount">People in the workspace.</param>
/// <param name="AgentCount">The products' agents in the workspace (Teams only); they count against the members limit too.</param>
public sealed record WorkspaceDto(
    string Id,
    string Slug,
    string Name,
    WorkspaceKind Kind,
    WorkspaceRole Role,
    int MemberCount,
    DateTime CreatedAt,
    WorkspacePermissions Permissions,
    int AgentCount = 0)
{
    public static WorkspaceDto From(Workspace workspace, string accountId)
    {
        var role = workspace.RequireMember(accountId).Role;
        var team = workspace.Kind == WorkspaceKind.Team;
        var owners = workspace.Members.Count(m => m.Role == WorkspaceRole.Owner);
        return new WorkspaceDto(
            workspace.Id,
            workspace.Slug,
            workspace.Name,
            workspace.Kind,
            role,
            workspace.Members.Count,
            workspace.CreatedAt,
            new WorkspacePermissions(
                CanRename: role.CanManageMembers(),
                CanManageMembers: team && role.CanManageMembers(),
                CanDelete: team && role == WorkspaceRole.Owner,
                CanTransferOwnership: team && role == WorkspaceRole.Owner,
                CanLeave: team && !(role == WorkspaceRole.Owner && owners == 1),
                CanManageEmailDomains: team && role == WorkspaceRole.Owner),
            workspace.Agents.Count);
    }

    /// <summary>Personal first, then by name, so lists match the order of the <c>workspaces</c> claim.</summary>
    public static IEnumerable<T> InClaimOrder<T>(IEnumerable<T> items, Func<T, WorkspaceKind> kind, Func<T, string> name, Func<T, string> id) =>
        items.OrderBy(i => kind(i) == WorkspaceKind.Personal ? 0 : 1)
            .ThenBy(name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(id, StringComparer.Ordinal);
}

/// <param name="LastActiveAt">
/// When the person last signed in (in any product) or used the account center; only for Owners and Admins, null for
/// everyone else.
/// </param>
public sealed record MemberDto(
    string AccountId,
    string Name,
    string Email,
    WorkspaceRole Role,
    bool Billable,
    DateTime JoinedAt,
    bool IsYou,
    DateTime? LastActiveAt = null);

/// <summary>
/// A product's agent in a Team, for the account center. <paramref name="CreatedByName"/> and
/// <paramref name="CreatedByEmail"/> are the creator's while they are still a member of the Team, and empty once
/// they aren't (the account center then says "a former member"), as people outside a Team aren't shown in it. The
/// creator's identity provider subject is never shown: it would link them across products for every member.
/// </summary>
public sealed record AgentDto(
    string Id,
    string Product,
    string ProductName,
    string Name,
    WorkspaceRole Role,
    bool Billable,
    string CreatedByName,
    string CreatedByEmail,
    DateTime CreatedAt);
