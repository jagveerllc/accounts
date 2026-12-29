using Accounts.Domain.Common;

namespace Accounts.Domain.Invitations;

/// <summary>
/// An email address that people invited, to a Team or to something in an app (saas-design.md 12.17), whether or not it
/// has an account. Only its hash is kept: enough to limit how often it is written to and to remember that its owner
/// wants no invitations. Deleted <see cref="Retention"/> after the last invitation, unless it is blocked.
/// </summary>
public sealed class InvitedAddress
{
    /// <summary>How many invitations one address gets a day (UTC), from everyone together.</summary>
    public const int DailyLimit = 5;

    /// <summary>How many invitations one person sends by email in 24 hours, to Teams and from the apps together.</summary>
    public const int SenderDailyLimit = 50;

    public const int HashLength = 64;
    public const int UnsubscribeTokenMaxLength = 64;

    /// <summary>How long the link that stops invitations works after the last one.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private InvitedAddress()
    {
    }

    /// <summary>Purpose-specific keyed digest of the normalized address.</summary>
    public string AddressHash { get; private set; } = string.Empty;

    /// <summary>The secret in the unsubscribe links of its invitations. It can only turn invitations off.</summary>
    public string UnsubscribeToken { get; private set; } = string.Empty;

    public DateTime LastInvitedAt { get; private set; }

    /// <summary>The invitations on the day of <see cref="LastInvitedAt"/>.</summary>
    public int InvitedThatDay { get; private set; }

    /// <summary>Since when its owner wants no invitations. Only an independently reviewed request by the verified owner can lift it.</summary>
    public DateTime? BlockedAt { get; private set; }

    public bool IsBlocked => BlockedAt.HasValue;
    public Guid? Reinstatement { get; private set; }

    public void RequestReinstatement(Guid? consent)
    {
        if (!IsBlocked) throw DomainException.Conflict("stale-revision", "The invitation preference changed.");
        Reinstatement = consent;
    }

    public void Reinstate(Guid consent)
    {
        if (!IsBlocked || Reinstatement != consent || consent == Guid.Empty)
            throw DomainException.Conflict("stale-revision", "The invitation preference changed.");
        BlockedAt = null;
        Reinstatement = null;
    }

    public static InvitedAddress Create(string addressHash, string unsubscribeToken, DateTime now) =>
        new() { AddressHash = addressHash, UnsubscribeToken = unsubscribeToken, LastInvitedAt = now };

    /// <summary>Counts an invitation that is about to be sent. A blocked address gets none, so none is counted.</summary>
    public void Invite(DateTime now)
    {
        if (IsBlocked)
            return;
        var today = LastInvitedAt.Date == now.Date ? InvitedThatDay : 0;
        if (today >= DailyLimit)
            throw DomainException.TooMany("too-many-invitations",
                "This address got several invitations today. Try again tomorrow.");
        InvitedThatDay = today + 1;
        LastInvitedAt = now;
    }

    public void Block(DateTime now)
    {
        BlockedAt ??= now;
        Reinstatement = null;
    }
}
