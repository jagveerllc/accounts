using Accounts.Domain.Common;

namespace Accounts.Domain.Workspaces;

/// <summary>
/// A product's agent in a Team: a principal of its own, not a person. It has no identity provider user, no email
/// and no <c>Account</c>, so it never signs in, never has a Personal workspace and never controls billing. The
/// product that created it authenticates it itself and refers to it by <see cref="AgentRef"/> (its own ID for the
/// agent). Agents are Members or Viewers only; a Member agent takes a seat like a person does, and every agent counts
/// against the members limit. Agents never appear in anyone's <c>workspaces</c> claim.
/// </summary>
public sealed class WorkspaceAgent
{
    public const int NameMaxLength = 100;
    public const int AgentRefMaxLength = 128;
    public const int ProductMaxLength = 40;

    private WorkspaceAgent()
    {
    }

    internal WorkspaceAgent(
        string workspaceId, string product, string agentRef, string name, WorkspaceRole role, string createdBySub, DateTime now)
    {
        Id = Ids.New(Ids.Agent, now);
        WorkspaceId = workspaceId;
        Product = product;
        AgentRef = agentRef;
        Name = ShownName.Valid(name, NameMaxLength);
        Role = ValidRole(role);
        CreatedBySub = createdBySub;
        CreatedAt = now;
    }

    public string Id { get; private set; } = string.Empty;

    public string WorkspaceId { get; private set; } = string.Empty;

    /// <summary>The catalog product the agent belongs to (<c>caxadia</c>). Only that product sees or changes it.</summary>
    public string Product { get; private set; } = string.Empty;

    /// <summary>A stable creation reference supplied by the product. Unique per workspace and product.</summary>
    public string AgentRef { get; private set; } = string.Empty;

    public string Name { get; private set; } = string.Empty;

    /// <summary>What people call it by, from the same set as the workspaces' addresses. Null until it has one.</summary>
    public string? Handle { get; private set; }

    /// <summary><see cref="WorkspaceRole.Member"/> or <see cref="WorkspaceRole.Viewer"/>.</summary>
    public WorkspaceRole Role { get; private set; }

    /// <summary>The identity provider subject of the person who created the agent.</summary>
    public string CreatedBySub { get; private set; } = string.Empty;

    public DateTime CreatedAt { get; private set; }

    internal void ChangeRole(WorkspaceRole role) => Role = ValidRole(role);

    internal void Rename(string name) => Name = ShownName.Valid(name, NameMaxLength);

    internal void ChangeHandle(string? handle) => Handle = handle;

    /// <summary>Agents are Members or Viewers: they never manage members, settings or billing.</summary>
    public static bool IsAllowedRole(WorkspaceRole role) => role is WorkspaceRole.Member or WorkspaceRole.Viewer;

    internal static WorkspaceRole ValidRole(WorkspaceRole role) =>
        IsAllowedRole(role)
            ? role
            : throw DomainException.Invalid("invalid-role", "An agent is a Member or a Viewer.");
}

/// <summary>
/// A members or seat limit refused a change (<c>member-limit</c>, <c>seat-limit</c>). The API links to the
/// workspace's members page, where people make room or add seats.
/// </summary>
public sealed class WorkspaceLimitException : DomainException
{
    public WorkspaceLimitException(string workspaceId, string code, string message)
        : base(DomainErrorKind.Conflict, code, message) => WorkspaceId = workspaceId;

    public string WorkspaceId { get; }
}
