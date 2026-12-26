namespace Accounts.Domain.Workspaces;

/// <summary>The same roles in every product (saas-design.md 12.4). Declared from most to least powerful.</summary>
public enum WorkspaceRole
{
    /// <summary>Everything, including billing, deleting the workspace and transferring ownership.</summary>
    Owner,

    /// <summary>Manages members, invitations and roles below Owner, and workspace settings.</summary>
    Admin,

    /// <summary>Uses the products, and creates and edits content.</summary>
    Member,

    /// <summary>Reads the workspace's content. Doesn't take a seat.</summary>
    Viewer
}

public static class WorkspaceRoles
{
    /// <summary>Owners, Admins and Members take a seat; Viewers don't.</summary>
    public static bool IsBillable(this WorkspaceRole role) => role != WorkspaceRole.Viewer;

    /// <summary>Owners and Admins manage members, invitations and settings.</summary>
    public static bool CanManageMembers(this WorkspaceRole role) => role is WorkspaceRole.Owner or WorkspaceRole.Admin;

    /// <summary>Owners, Admins and Members use the products (metered actions included).</summary>
    public static bool CanUseProducts(this WorkspaceRole role) => role.IsBillable();
}
