using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;

namespace Accounts.Domain.Invitations;

public enum InvitationStatus
{
    Pending,
    Accepted,
    Revoked,
    Expired
}

/// <summary>
/// An invitation to join a Team by email. Only a hash of the token is stored. Accepting needs the token AND a
/// signed-in account whose verified email matches, ignoring case.
/// </summary>
public sealed class Invitation
{
    public const int EmailMaxLength = 254;

    private Invitation()
    {
    }

    public string Id { get; private set; } = string.Empty;

    public string WorkspaceId { get; private set; } = string.Empty;

    public string Email { get; private set; } = string.Empty;

    public string EmailNormalized { get; private set; } = string.Empty;

    public WorkspaceRole Role { get; private set; }

    /// <summary>Lowercase hex SHA-256 of the token.</summary>
    public string TokenHash { get; private set; } = string.Empty;

    public string InvitedByAccountId { get; private set; } = string.Empty;

    public DateTime CreatedAt { get; private set; }

    public DateTime ExpiresAt { get; private set; }

    public DateTime? AcceptedAt { get; private set; }

    public string? AcceptedByAccountId { get; private set; }

    public DateTime? RevokedAt { get; private set; }

    /// <summary>When the invitation was last sent again (<see cref="Renew"/>), or null if it never was.</summary>
    public DateTime? LastSentAt { get; private set; }

    public static Invitation Create(
        Workspace workspace, string email, WorkspaceRole role, string invitedByAccountId, string tokenHash,
        DateTime now, TimeSpan lifetime)
    {
        var trimmed = (email ?? string.Empty).Trim();
        if (trimmed.Length is 0 or > EmailMaxLength || !trimmed.Contains('@'))
            throw DomainException.Invalid("invalid-email", "Enter a valid email address.");

        return new Invitation
        {
            Id = Ids.New(Ids.Invitation, now),
            WorkspaceId = workspace.Id,
            Email = trimmed,
            EmailNormalized = Account.NormalizeEmail(trimmed),
            Role = role,
            TokenHash = tokenHash,
            InvitedByAccountId = invitedByAccountId,
            CreatedAt = now,
            ExpiresAt = now + lifetime
        };
    }

    public InvitationStatus StatusAt(DateTime now) =>
        AcceptedAt.HasValue ? InvitationStatus.Accepted
        : RevokedAt.HasValue ? InvitationStatus.Revoked
        : now >= ExpiresAt ? InvitationStatus.Expired
        : InvitationStatus.Pending;

    public void Revoke(DateTime now)
    {
        if (StatusAt(now) != InvitationStatus.Pending)
            throw DomainException.Conflict("invitation-not-pending", "Only pending invitations can be revoked.");
        RevokedAt = now;
    }

    /// <summary>
    /// Sends a pending or expired invitation again: a new token (the old link stops working) and a new expiry from
    /// <paramref name="now"/>, from whoever sends it now. Accepted and revoked invitations can't be renewed.
    /// </summary>
    public void Renew(string invitedByAccountId, string tokenHash, DateTime now, TimeSpan lifetime)
    {
        EnsureRenewable(now);
        InvitedByAccountId = invitedByAccountId;
        TokenHash = tokenHash;
        ExpiresAt = now + lifetime;
        LastSentAt = now;
    }

    /// <summary>Checks that <see cref="Renew"/> may send this invitation again: it is pending or expired.</summary>
    public void EnsureRenewable(DateTime now)
    {
        switch (StatusAt(now))
        {
            case InvitationStatus.Accepted:
                throw DomainException.Conflict("invitation-accepted", "This invitation has already been used.");
            case InvitationStatus.Revoked:
                throw DomainException.Conflict("invitation-revoked", "This invitation was revoked.");
        }
    }

    /// <summary>
    /// Checks the invitation can be accepted by <paramref name="account"/> and marks it accepted. The caller adds
    /// the membership (<see cref="Workspace.AddMember"/>) in the same transaction.
    /// </summary>
    public void Accept(Account account, DateTime now)
    {
        switch (StatusAt(now))
        {
            case InvitationStatus.Accepted:
                throw DomainException.Conflict("invitation-accepted", "This invitation has already been used.");
            case InvitationStatus.Revoked:
                throw DomainException.Conflict("invitation-revoked", "This invitation was revoked.");
            case InvitationStatus.Expired:
                throw DomainException.Conflict("invitation-expired",
                    "This invitation has expired. Ask for a new one.");
        }

        if (!account.EmailVerified)
            throw DomainException.Forbidden("email-not-verified",
                "Verify your email address before accepting an invitation.");
        if (!account.HasVerifiedEmail(Email))
            throw DomainException.Forbidden("email-mismatch",
                "This invitation was sent to a different email address. Sign in with that address to accept it.");

        AcceptedAt = now;
        AcceptedByAccountId = account.Id;
    }
}
