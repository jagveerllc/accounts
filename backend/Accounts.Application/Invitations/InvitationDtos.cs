using Accounts.Domain.Invitations;
using Accounts.Domain.Workspaces;

namespace Accounts.Application.Invitations;

/// <param name="LastSentAt">When it was last sent again (resend), or null.</param>
public sealed record InvitationDto(
    string Id,
    string Email,
    WorkspaceRole Role,
    InvitationStatus Status,
    string InvitedBy,
    DateTime CreatedAt,
    DateTime ExpiresAt,
    DateTime? LastSentAt)
{
    public static InvitationDto From(Invitation invitation, string invitedBy, DateTime now) =>
        new(invitation.Id, invitation.Email, invitation.Role, invitation.StatusAt(now), invitedBy,
            invitation.CreatedAt, invitation.ExpiresAt, invitation.LastSentAt);
}

/// <param name="AcceptUrl">The link in the email. Only the inviter sees it, once; it only works for the invited, verified email.</param>
/// <param name="EmailSent">False when the email failed or the address wants no invitations; the invitation exists and the link can be shared by hand.</param>
public sealed record CreatedInvitationDto(InvitationDto Invitation, string AcceptUrl, bool EmailSent);

/// <summary>What the accept page shows before sign-in. The email is masked.</summary>
public sealed record InvitationPreviewDto(
    string WorkspaceName,
    WorkspaceKind WorkspaceKind,
    WorkspaceRole Role,
    string InvitedBy,
    string EmailHint,
    InvitationStatus Status,
    DateTime ExpiresAt);
