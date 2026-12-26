namespace Accounts.Domain.Workspaces;

/// <summary>An account in a workspace, with a role.</summary>
public sealed class WorkspaceMember
{
    private WorkspaceMember()
    {
    }

    internal WorkspaceMember(string workspaceId, string accountId, WorkspaceRole role, DateTime now)
    {
        WorkspaceId = workspaceId;
        AccountId = accountId;
        Role = role;
        JoinedAt = now;
    }

    public string WorkspaceId { get; private set; } = string.Empty;

    public string AccountId { get; private set; } = string.Empty;

    public WorkspaceRole Role { get; private set; }

    public DateTime JoinedAt { get; private set; }

    internal void ChangeRole(WorkspaceRole role) => Role = role;
}
