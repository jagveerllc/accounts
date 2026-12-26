namespace Accounts.Domain.Workspaces;

public enum WorkspaceKind
{
    /// <summary>Created with every account. Exactly one member; can't be deleted or invited to.</summary>
    Personal,

    /// <summary>A workspace with members. Any account can create one.</summary>
    Team
}
