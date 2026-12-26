using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;

namespace Accounts.Domain.Invitations;

public enum InviteLinkStatus
{
    Active,
    Expired,
    UsedUp,
    Revoked
}

/// <summary>
/// A link anyone can use to join a Team (saas-design.md 12.4, "Joining a Team"), as a Member or Viewer, until it
/// expires (at most <see cref="MaxLifetimeDays"/> days) or has been used <see cref="MaxUses"/> times (at most
/// <see cref="UseLimit"/>). Joining needs a signed-in account with a verified email. Only a hash of the token is
/// stored, so the link is shown once, when it is created or renewed. Owners and Admins create, revoke and renew links
/// through <see cref="Workspace"/>.
/// </summary>
public sealed class InviteLink
{
    public const int MaxLifetimeDays = 30;
    public const int UseLimit = 400;

    /// <summary>How many active links one Team may have.</summary>
    public const int MaxActivePerWorkspace = 20;

    private InviteLink()
    {
    }

    public string Id { get; private set; } = string.Empty;

    public string WorkspaceId { get; private set; } = string.Empty;

    /// <summary>The role people join with: Member or Viewer.</summary>
    public WorkspaceRole Role { get; private set; }

    /// <summary>Lowercase hex SHA-256 of the token.</summary>
    public string TokenHash { get; private set; } = string.Empty;

    public string CreatedByAccountId { get; private set; } = string.Empty;

    public DateTime CreatedAt { get; private set; }

    public DateTime ExpiresAt { get; private set; }

    /// <summary>How many people may join with the link (since it was created or last renewed).</summary>
    public int MaxUses { get; private set; }

    /// <summary>How many people joined with it since it was created or last renewed. The concurrency token.</summary>
    public int UseCount { get; private set; }

    public DateTime? LastUsedAt { get; private set; }

    public DateTime? RevokedAt { get; private set; }

    /// <summary>When the link was last renewed (a new address, expiry and use count), or null if it never was.</summary>
    public DateTime? RenewedAt { get; private set; }

    internal static InviteLink Create(
        string workspaceId, WorkspaceRole role, int lifetimeDays, int maxUses, string createdByAccountId, string tokenHash,
        DateTime now) =>
        new()
        {
            Id = Ids.New(Ids.InviteLink, now),
            WorkspaceId = workspaceId,
            Role = ValidRole(role),
            TokenHash = tokenHash,
            CreatedByAccountId = createdByAccountId,
            CreatedAt = now,
            ExpiresAt = now.AddDays(ValidLifetime(lifetimeDays)),
            MaxUses = ValidMaxUses(maxUses)
        };

    public InviteLinkStatus StatusAt(DateTime now) =>
        RevokedAt.HasValue ? InviteLinkStatus.Revoked
        : now >= ExpiresAt ? InviteLinkStatus.Expired
        : UseCount >= MaxUses ? InviteLinkStatus.UsedUp
        : InviteLinkStatus.Active;

    internal void Revoke(DateTime now)
    {
        if (RevokedAt.HasValue)
            throw Revoked();
        RevokedAt = now;
    }

    /// <summary>Revokes the link because its Team was deleted (the Team's log is gone with it, so nothing is recorded).</summary>
    public void RevokeWithTeam(DateTime now) => RevokedAt ??= now;

    /// <summary>
    /// A new token (the old address stops working), a new expiry from <paramref name="now"/> and a fresh use count.
    /// Revoked links can't be renewed.
    /// </summary>
    internal void Renew(string tokenHash, int lifetimeDays, int maxUses, DateTime now)
    {
        if (RevokedAt.HasValue)
            throw Revoked();
        var lifetime = ValidLifetime(lifetimeDays);
        MaxUses = ValidMaxUses(maxUses);
        TokenHash = tokenHash;
        ExpiresAt = now.AddDays(lifetime);
        UseCount = 0;
        RenewedAt = now;
    }

    /// <summary>Checks that someone may join with the link now.</summary>
    internal void EnsureUsable(DateTime now)
    {
        switch (StatusAt(now))
        {
            case InviteLinkStatus.Revoked:
                throw Revoked();
            case InviteLinkStatus.Expired:
                throw DomainException.Conflict("invite-link-expired", "This invite link has expired. Ask for a new one.");
            case InviteLinkStatus.UsedUp:
                throw DomainException.Conflict("invite-link-used-up",
                    "This invite link has been used as often as it allows. Ask for a new one.");
        }
    }

    internal void RecordUse(DateTime now)
    {
        UseCount++;
        LastUsedAt = now;
    }

    public static WorkspaceRole ValidRole(WorkspaceRole role) =>
        role is WorkspaceRole.Member or WorkspaceRole.Viewer
            ? role
            : throw DomainException.Invalid("invalid-role",
                "Invite links add Members or Viewers. Invite Owners and Admins by email.");

    private static int ValidLifetime(int days) =>
        days is >= 1 and <= MaxLifetimeDays
            ? days
            : throw DomainException.Invalid("invalid-expiry", $"An invite link expires after 1 to {MaxLifetimeDays} days.");

    private static int ValidMaxUses(int uses) =>
        uses is >= 1 and <= UseLimit
            ? uses
            : throw DomainException.Invalid("invalid-max-uses", $"An invite link can be used 1 to {UseLimit} times.");

    private static DomainException Revoked() =>
        DomainException.Conflict("invite-link-revoked", "This invite link was revoked.");
}
