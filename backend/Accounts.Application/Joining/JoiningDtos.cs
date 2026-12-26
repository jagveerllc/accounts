using Accounts.Domain.Invitations;
using Accounts.Domain.Workspaces;

namespace Accounts.Application.Joining;

/// <param name="AddedBy">The name of the Owner who added it, as they are now (empty once their account is gone).</param>
public sealed record EmailDomainDto(string Domain, string AddedBy, DateTime CreatedAt);

/// <summary>
/// A Team the caller can join because it allows the domain of the caller's verified email (<paramref name="Domain"/>).
/// <paramref name="MemberCount"/> counts people.
/// </summary>
public sealed record JoinableTeamDto(string Id, string Slug, string Name, int MemberCount, string Domain);

/// <param name="UseCount">People who joined with it since it was created or last renewed.</param>
/// <param name="CreatedBy">The name of the person who created it, as they are now.</param>
public sealed record InviteLinkDto(
    string Id,
    WorkspaceRole Role,
    InviteLinkStatus Status,
    string CreatedBy,
    DateTime CreatedAt,
    DateTime ExpiresAt,
    int MaxUses,
    int UseCount,
    DateTime? LastUsedAt,
    DateTime? RenewedAt)
{
    public static InviteLinkDto From(InviteLink link, string createdBy, DateTime now) =>
        new(link.Id, link.Role, link.StatusAt(now), createdBy, link.CreatedAt, link.ExpiresAt, link.MaxUses,
            link.UseCount, link.LastUsedAt, link.RenewedAt);
}

/// <param name="Url">The link. Only its hash is stored, so this is the only time it is shown.</param>
public sealed record CreatedInviteLinkDto(InviteLinkDto Link, string Url);

/// <summary>What the join page shows before sign-in (anonymous: the token is the secret).</summary>
public sealed record InviteLinkPreviewDto(
    string WorkspaceName,
    WorkspaceRole Role,
    string CreatedBy,
    int MemberCount,
    InviteLinkStatus Status,
    DateTime ExpiresAt);
