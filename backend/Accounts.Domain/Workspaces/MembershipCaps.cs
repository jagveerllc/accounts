namespace Accounts.Domain.Workspaces;

/// <summary>
/// Caps on a workspace's membership from its entitlements. <see cref="MaxMembers"/> counts every member;
/// <see cref="MaxSeats"/> counts billable members (Owner, Admin, Member) only. Null means no cap.
/// </summary>
public sealed record MembershipCaps(int? MaxMembers, int? MaxSeats)
{
    public static readonly MembershipCaps None = new(null, null);
}
