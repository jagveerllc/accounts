using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Application.Workspaces;
using Accounts.Domain.Common;
using Accounts.Domain.Invitations;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Invitations;

/// <summary>Revokes a pending invitation. Owners and Admins.</summary>
public sealed record RevokeInvitationCommand(string AccountId, string WorkspaceRef, string InvitationId) : IRequest;

public sealed class RevokeInvitationCommandValidator : AbstractValidator<RevokeInvitationCommand>
{
    public RevokeInvitationCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.InvitationId).NotEmpty().MaximumLength(64);
    }
}

public sealed class RevokeInvitationCommandHandler : IRequestHandler<RevokeInvitationCommand>
{
    private readonly IAccountsDbContext _db;
    private readonly TimeProvider _time;

    public RevokeInvitationCommandHandler(IAccountsDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public Task Handle(RevokeInvitationCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
            workspace.RequireManager(request.AccountId);

            var invitation = await _db.Invitations
                .FirstOrDefaultAsync(i => i.Id == request.InvitationId.Trim().ToLowerInvariant() && i.WorkspaceId == workspace.Id, cancellationToken)
                ?? throw DomainException.NotFound("invitation-not-found", "Invitation not found.");
            var now = _time.GetUtcNow().UtcDateTime;
            workspace.RecordInvitation(WorkspaceActivity.InvitationRevoked, now, request.AccountId, invitation);
            invitation.Revoke(now);

            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
}

/// <summary>
/// Accepts an invitation. Needs the token from the link AND a signed-in account whose verified email matches
/// the invitation (ignoring case). Fails cleanly when the workspace has no room left. Accepting an invitation
/// you already accepted returns the workspace again.
/// </summary>
public sealed record AcceptInvitationCommand(string AccountId, string Token) : IRequest<WorkspaceDto>;

public sealed class AcceptInvitationCommandValidator : AbstractValidator<AcceptInvitationCommand>
{
    public AcceptInvitationCommandValidator() => RuleFor(c => c.Token).NotEmpty().MaximumLength(256);
}

public sealed class AcceptInvitationCommandHandler : IRequestHandler<AcceptInvitationCommand, WorkspaceDto>
{
    private readonly IAccountsDbContext _db;
    private readonly EntitlementService _entitlements;
    private readonly TimeProvider _time;

    public AcceptInvitationCommandHandler(IAccountsDbContext db, EntitlementService entitlements, TimeProvider time)
    {
        _db = db;
        _entitlements = entitlements;
        _time = time;
    }

    public Task<WorkspaceDto> Handle(AcceptInvitationCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var hash = InvitationTokens.Hash(request.Token);
            // Read the workspace version before loading mutable invitation state. A concurrent
            // resend or revoke must either be visible here or conflict when the member is added.
            var workspaceId = await _db.Invitations.AsNoTracking().Where(i => i.TokenHash == hash)
                .Select(i => i.WorkspaceId).FirstOrDefaultAsync(cancellationToken)
                ?? throw PreviewInvitationQueryHandler.NotFound();
            var account = await _db.Accounts.FirstOrDefaultAsync(a => a.Id == request.AccountId, cancellationToken)
                ?? throw DomainException.NotFound("account-not-found", "Account not found.");
            var workspace = await _db.Workspaces.Include(w => w.Members)
                .FirstOrDefaultAsync(w => w.Id == workspaceId && w.DeletedAt == null, cancellationToken)
                ?? throw DomainException.Conflict("workspace-deleted", "This workspace no longer exists.");

            var invitation = await _db.Invitations.FirstOrDefaultAsync(
                i => i.WorkspaceId == workspaceId && i.TokenHash == hash, cancellationToken)
                ?? throw PreviewInvitationQueryHandler.NotFound();
            if (invitation.AcceptedByAccountId == account.Id && workspace.FindMember(account.Id) is not null)
                return WorkspaceDto.From(workspace, account.Id);

            invitation.Accept(account, now);
            await _db.EnsureRoomForWorkspaceAsync(account.Id, cancellationToken);
            var entitlements = await _entitlements.ForAsync(workspace, cancellationToken);
            if (invitation.Role == WorkspaceRole.Owner)
                await _db.EnsureMayOwnAsync(_entitlements, entitlements, account.Id, cancellationToken);
            workspace.AddMember(account, invitation.Role, entitlements.Caps, now);
            await _db.SaveChangesAsync(cancellationToken);
            return WorkspaceDto.From(workspace, account.Id);
        }, cancellationToken);
}
