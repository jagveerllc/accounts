using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Invitations;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Invitations;

/// <summary>
/// How often people are written to who may have no account: what is remembered about invited addresses
/// (<see cref="InvitedAddress"/>, found by the address itself), and how many invitations one person sends.
/// </summary>
internal static class InvitedAddresses
{
    private const string Kind = "invitation";

    /// <summary>The address, tracked; added when nobody invited it before.</summary>
    public static async Task<InvitedAddress> InvitedAddressForUpdateAsync(
        this IAccountsDbContext db, PrivacyHashes hashes, string email, DateTime now, CancellationToken cancellationToken)
    {
        var candidates = hashes.Invitation(email);
        var address = await db.InvitedAddresses.FirstOrDefaultAsync(a => candidates.Contains(a.AddressHash), cancellationToken);
        if (address is null)
            db.InvitedAddresses.Add(address = InvitedAddress.Create(candidates[0], InvitationTokens.Create().Token, now));
        return address;
    }

    /// <summary>
    /// Refuses another invitation once a person sent <see cref="InvitedAddress.SenderDailyLimit"/> in 24 hours, to Teams
    /// (again too) and from the apps together.
    /// </summary>
    public static async Task EnsureMayInviteAsync(
        this IAccountsDbContext db, string senderAccountId, DateTime now, CancellationToken cancellationToken)
    {
        var since = now.AddDays(-1);
        var toTeams = await db.WorkspaceActivities.CountAsync(
            a => a.ActorAccountId == senderAccountId && a.At > since &&
                 (a.Action == WorkspaceActivity.InvitationSent || a.Action == WorkspaceActivity.InvitationResent), cancellationToken);
        var fromApps = await db.NotificationEmails.CountAsync(
            e => e.AccountId == senderAccountId && e.Kind == NotificationKind.AppInvitation && e.CreatedAt > since, cancellationToken);
        if (toTeams + fromApps >= InvitedAddress.SenderDailyLimit)
            throw DomainException.TooMany("too-many-invitations",
                $"You can invite {InvitedAddress.SenderDailyLimit} people a day by email. Try again tomorrow.");
    }

    /// <summary>The page that stops invitations to the address, and the same for mail programs, which POST to it (RFC 8058).</summary>
    public static (string Page, string OneClick) UnsubscribeUrls(this AppOptions app, InvitedAddress address)
    {
        var query = $"?token={address.UnsubscribeToken}&kind={Kind}";
        return (app.BuildUrl("/unsubscribe" + query), app.BuildUrl("/api/email/unsubscribe" + query));
    }
}
