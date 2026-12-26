namespace Accounts.Domain.Workspaces;

/// <summary>
/// One entry in a workspace's activity log: who did what to whom, recorded with the change in the same transaction
/// (saas-design.md 12.4). The actor is a person (<see cref="ActorAccountId"/>), a product acting on its own
/// (<see cref="ActorProduct"/> without an account), or both when a product acts for a person. Names are resolved when
/// the log is read, so a renamed or deleted account shows as it is now; <see cref="Subject"/> keeps what can't be
/// looked up later (an invited address, a removed agent's name).
/// </summary>
public sealed class WorkspaceActivity
{
    public const int SubjectMaxLength = 320;
    public const int ValueMaxLength = 200;

    public const string WorkspaceCreated = "workspace.created";
    public const string WorkspaceRenamed = "workspace.renamed";
    public const string WorkspaceSlugChanged = "workspace.slug_changed";
    public const string MemberJoined = "member.joined";
    public const string MemberJoinedByDomain = "member.joined_by_domain";
    public const string MemberJoinedByLink = "member.joined_by_link";
    public const string MemberRoleChanged = "member.role_changed";
    public const string MemberRemoved = "member.removed";
    public const string MemberLeft = "member.left";
    public const string OwnershipTransferred = "ownership.transferred";
    public const string InvitationSent = "invitation.sent";
    public const string InvitationResent = "invitation.resent";
    public const string InvitationRevoked = "invitation.revoked";
    public const string InviteLinkCreated = "invite_link.created";
    public const string InviteLinkRenewed = "invite_link.renewed";
    public const string InviteLinkRevoked = "invite_link.revoked";
    public const string EmailDomainAdded = "email_domain.added";
    public const string EmailDomainRemoved = "email_domain.removed";
    public const string AgentAdded = "agent.added";
    public const string AgentRenamed = "agent.renamed";
    public const string AgentRoleChanged = "agent.role_changed";
    public const string AgentRemoved = "agent.removed";
    public const string PlanChanged = "billing.plan_changed";
    public const string PlanChangeScheduled = "billing.change_scheduled";
    public const string PlanChangeDropped = "billing.change_dropped";
    public const string PlanCancelled = "billing.cancelled";
    public const string PlanResumed = "billing.resumed";
    public const string OnDemandChanged = "billing.on_demand_changed";

    private WorkspaceActivity()
    {
    }

    public long Id { get; private set; }

    public string WorkspaceId { get; private set; } = string.Empty;

    public DateTime At { get; private set; }

    public string Action { get; private set; } = string.Empty;

    public string? ActorAccountId { get; private set; }

    /// <summary>The product that made the change through the workspace service API, if one did.</summary>
    public string? ActorProduct { get; private set; }

    /// <summary>The person the change was about, if any.</summary>
    public string? TargetAccountId { get; private set; }

    /// <summary>What the change was about when it isn't a person: an invited address, an agent's name.</summary>
    public string? Subject { get; private set; }

    /// <summary>The product the change was about: an agent's.</summary>
    public string? Product { get; private set; }

    /// <summary>The value before the change (a role, a name), when it has one.</summary>
    public string? From { get; private set; }

    /// <summary>The value after the change.</summary>
    public string? To { get; private set; }

    public static WorkspaceActivity Create(
        string workspaceId, string action, DateTime at, string? actorAccountId, string? actorProduct = null,
        string? targetAccountId = null, string? subject = null, string? from = null, string? to = null,
        string? product = null) =>
        new()
        {
            WorkspaceId = workspaceId,
            Action = action,
            At = at,
            ActorAccountId = actorAccountId,
            ActorProduct = actorProduct,
            TargetAccountId = targetAccountId,
            Subject = Clip(subject, SubjectMaxLength),
            Product = product,
            From = Clip(from, ValueMaxLength),
            To = Clip(to, ValueMaxLength)
        };

    private static string? Clip(string? value, int maxLength) =>
        value is null || value.Length <= maxLength ? value : value[..maxLength];
}
