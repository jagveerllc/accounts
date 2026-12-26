using Accounts.Application.Abstractions;
using Accounts.Domain.Invitations;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Joining;

/// <summary>What deleting a Team does to the ways of joining it.</summary>
public static class TeamJoining
{
    /// <summary>
    /// Revokes the deleted Team's pending invitations and its invite links and drops its allowed email domains, saved
    /// with the caller's next <c>SaveChangesAsync</c>. The ended invitations and links are pruned later
    /// (<see cref="PruneEndedInvitationsCommand"/>).
    /// </summary>
    public static async Task CloseAsync(IAccountsDbContext db, string workspaceId, DateTime now, CancellationToken cancellationToken)
    {
        var pending = await db.Invitations
            .Where(i => i.WorkspaceId == workspaceId && i.AcceptedAt == null && i.RevokedAt == null && i.ExpiresAt > now)
            .ToListAsync(cancellationToken);
        foreach (var invitation in pending)
            invitation.Revoke(now);

        var links = await db.InviteLinks.Where(l => l.WorkspaceId == workspaceId && l.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var link in links)
            link.RevokeWithTeam(now);

        db.AllowedEmailDomains.RemoveRange(
            await db.AllowedEmailDomains.Where(d => d.WorkspaceId == workspaceId).ToListAsync(cancellationToken));
    }
}

/// <summary>
/// Deletes invitations and invite links that ended (accepted, revoked or expired; a link also used up) more than
/// <see cref="Retention"/> ago, at most <see cref="BatchSize"/> of each per call. The invitee's address then stays only in the
/// Team's activity log, for a year. Deleting a Team revokes its pending ones (<see cref="TeamJoining.CloseAsync"/>), so they go
/// <see cref="Retention"/> after the Team. Run by the reservation expiry worker with the other pruning.
/// </summary>
/// <returns>How many invitations and links were deleted.</returns>
public sealed record PruneEndedInvitationsCommand(int BatchSize = 1000) : IRequest<int>
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);
}

public sealed class PruneEndedInvitationsCommandHandler : IRequestHandler<PruneEndedInvitationsCommand, int>
{
    private readonly IAccountsDbContext _db;
    private readonly TimeProvider _time;

    public PruneEndedInvitationsCommandHandler(IAccountsDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task<int> Handle(PruneEndedInvitationsCommand request, CancellationToken cancellationToken)
    {
        var cutoff = _time.GetUtcNow().UtcDateTime - PruneEndedInvitationsCommand.Retention;
        var invitations = await _db.Invitations.AsNoTracking()
            .Where(i => i.AcceptedAt < cutoff || i.RevokedAt < cutoff ||
                        (i.AcceptedAt == null && i.RevokedAt == null && i.ExpiresAt < cutoff))
            .OrderBy(i => i.CreatedAt)
            .Select(i => i.Id)
            .Take(request.BatchSize)
            .ToListAsync(cancellationToken);
        var deleted = invitations.Count == 0
            ? 0
            : await _db.Invitations.Where(i => invitations.Contains(i.Id)).ExecuteDeleteAsync(cancellationToken);

        // A link ends when it is revoked, expires or is used up, whichever comes first.
        var links = await _db.InviteLinks.AsNoTracking()
            .Where(l => l.RevokedAt < cutoff || l.ExpiresAt < cutoff ||
                        (l.UseCount >= l.MaxUses && l.LastUsedAt < cutoff))
            .OrderBy(l => l.CreatedAt)
            .Select(l => l.Id)
            .Take(request.BatchSize)
            .ToListAsync(cancellationToken);
        if (links.Count > 0)
            deleted += await _db.InviteLinks.Where(l => links.Contains(l.Id)).ExecuteDeleteAsync(cancellationToken);
        return deleted;
    }
}
