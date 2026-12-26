using Accounts.Application.Abstractions;
using Accounts.Application.Workspaces;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Invitations;

/// <summary>A Team's invitations, newest first. Owners and Admins. Pending only unless <see cref="IncludeAll"/>.</summary>
public sealed record ListInvitationsQuery(string AccountId, string WorkspaceRef, bool IncludeAll = false)
    : IRequest<IReadOnlyList<InvitationDto>>;

public sealed class ListInvitationsQueryValidator : AbstractValidator<ListInvitationsQuery>
{
    public ListInvitationsQueryValidator() => RuleFor(q => q.WorkspaceRef).NotEmpty().MaximumLength(64);
}

public sealed class ListInvitationsQueryHandler : IRequestHandler<ListInvitationsQuery, IReadOnlyList<InvitationDto>>
{
    private readonly IAccountsDbContext _db;
    private readonly TimeProvider _time;

    public ListInvitationsQueryHandler(IAccountsDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task<IReadOnlyList<InvitationDto>> Handle(ListInvitationsQuery request, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        workspace.RequireManager(request.AccountId);

        var query = _db.Invitations.AsNoTracking().Where(i => i.WorkspaceId == workspace.Id);
        if (!request.IncludeAll)
            query = query.Where(i => i.AcceptedAt == null && i.RevokedAt == null && i.ExpiresAt > now);
        var invitations = await query.OrderByDescending(i => i.CreatedAt).Take(200).ToListAsync(cancellationToken);

        var inviterIds = invitations.Select(i => i.InvitedByAccountId).Distinct().ToList();
        var names = await _db.Accounts.AsNoTracking().Where(a => inviterIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => a.Name, cancellationToken);
        return invitations.Select(i => InvitationDto.From(i, names.GetValueOrDefault(i.InvitedByAccountId, ""), now)).ToList();
    }
}

/// <summary>What an invitation link is for, shown on the accept page (anonymous: the token is the secret).</summary>
public sealed record PreviewInvitationQuery(string Token) : IRequest<InvitationPreviewDto>;

public sealed class PreviewInvitationQueryValidator : AbstractValidator<PreviewInvitationQuery>
{
    public PreviewInvitationQueryValidator() => RuleFor(q => q.Token).NotEmpty().MaximumLength(256);
}

public sealed class PreviewInvitationQueryHandler : IRequestHandler<PreviewInvitationQuery, InvitationPreviewDto>
{
    private readonly IAccountsDbContext _db;
    private readonly TimeProvider _time;

    public PreviewInvitationQueryHandler(IAccountsDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task<InvitationPreviewDto> Handle(PreviewInvitationQuery request, CancellationToken cancellationToken)
    {
        var hash = InvitationTokens.Hash(request.Token);
        var invitation = await _db.Invitations.AsNoTracking().FirstOrDefaultAsync(i => i.TokenHash == hash, cancellationToken)
            ?? throw NotFound();
        var workspace = await _db.Workspaces.AsNoTracking()
            .FirstOrDefaultAsync(w => w.Id == invitation.WorkspaceId && w.DeletedAt == null, cancellationToken)
            ?? throw NotFound();
        var inviter = await _db.Accounts.AsNoTracking()
            .Where(a => a.Id == invitation.InvitedByAccountId).Select(a => a.Name).FirstOrDefaultAsync(cancellationToken);

        return new InvitationPreviewDto(
            workspace.Name, workspace.Kind, invitation.Role, inviter ?? string.Empty,
            InvitationTokens.EmailHint(invitation.Email), invitation.StatusAt(_time.GetUtcNow().UtcDateTime),
            invitation.ExpiresAt);
    }

    internal static DomainException NotFound() =>
        DomainException.NotFound("invitation-not-found", "This invitation link isn't valid.");
}
