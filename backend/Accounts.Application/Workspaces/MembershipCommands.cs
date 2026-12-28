using Accounts.Application.Abstractions;
using Accounts.Application.Billing;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Workspaces;

/// <summary>Soft-deletes a Team. Owners only; Personal workspaces can't be deleted.</summary>
public sealed record DeleteWorkspaceCommand(string AccountId, string WorkspaceRef) : IRequest;

/// <summary>The caller leaves a Team. The last Owner can't leave.</summary>
public sealed record LeaveWorkspaceCommand(string AccountId, string WorkspaceRef) : IRequest;

/// <summary>Makes another member an Owner and the caller an Admin. Owners only.</summary>
public sealed record TransferOwnershipCommand(string AccountId, string WorkspaceRef, string TargetAccountId)
    : IRequest<WorkspaceDto>;

/// <summary>Changes a member's role (12.4: Admins manage roles below Owner).</summary>
public sealed record ChangeMemberRoleCommand(string AccountId, string WorkspaceRef, string TargetAccountId, WorkspaceRole Role)
    : IRequest<MemberDto>;

/// <summary>Removes a member. Removing yourself is leaving.</summary>
public sealed record RemoveMemberCommand(string AccountId, string WorkspaceRef, string TargetAccountId) : IRequest;

public sealed class DeleteWorkspaceCommandValidator : AbstractValidator<DeleteWorkspaceCommand>
{
    public DeleteWorkspaceCommandValidator() => RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
}

public sealed class LeaveWorkspaceCommandValidator : AbstractValidator<LeaveWorkspaceCommand>
{
    public LeaveWorkspaceCommandValidator() => RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
}

public sealed class TransferOwnershipCommandValidator : AbstractValidator<TransferOwnershipCommand>
{
    public TransferOwnershipCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.TargetAccountId).NotEmpty().MaximumLength(64);
    }
}

public sealed class ChangeMemberRoleCommandValidator : AbstractValidator<ChangeMemberRoleCommand>
{
    public ChangeMemberRoleCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.TargetAccountId).NotEmpty().MaximumLength(64);
        RuleFor(c => c.Role).IsInEnum();
    }
}

public sealed class RemoveMemberCommandValidator : AbstractValidator<RemoveMemberCommand>
{
    public RemoveMemberCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.TargetAccountId).NotEmpty().MaximumLength(64);
    }
}

/// <summary>Handlers for membership changes. Each retries from fresh state if the workspace changed concurrently.</summary>
public sealed class MembershipCommandHandlers :
    IRequestHandler<DeleteWorkspaceCommand>,
    IRequestHandler<LeaveWorkspaceCommand>,
    IRequestHandler<TransferOwnershipCommand, WorkspaceDto>,
    IRequestHandler<ChangeMemberRoleCommand, MemberDto>,
    IRequestHandler<RemoveMemberCommand>
{
    private readonly IAccountsDbContext _db;
    private readonly EntitlementService _entitlements;
    private readonly OpenCheckouts _checkouts;
    private readonly BillingOptions _billing;
    private readonly TimeProvider _time;

    public MembershipCommandHandlers(
        IAccountsDbContext db, EntitlementService entitlements, OpenCheckouts checkouts, IOptions<BillingOptions> billing,
        TimeProvider time)
    {
        _db = db;
        _entitlements = entitlements;
        _checkouts = checkouts;
        _billing = billing.Value;
        _time = time;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// A team with a subscription that isn't ending can't be deleted: cancel it first. With billing, the deletion
    /// happens under the team's billing lock, after closing its open checkouts (<see cref="OpenCheckouts"/>), so no
    /// subscription or credit can be bought for it between the check and the deletion.
    /// </summary>
    public Task Handle(DeleteWorkspaceCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
            workspace.EnsureCanDelete(request.AccountId);
            if (!_billing.Enabled)
            {
                var subscribed = await _db.WorkspaceBillings.AsNoTracking()
                    .Where(b => b.WorkspaceId == workspace.Id && b.StripeSubscriptionId != null && !b.CancelAtPeriodEnd)
                    .Select(b => b.Status)
                    .ToListAsync(cancellationToken);
                if (subscribed.Any(status => status.IsLive()))
                    throw SubscriptionActive();
                workspace.Delete(request.AccountId, Now);
                await Joining.TeamJoining.CloseAsync(_db, workspace.Id, Now, cancellationToken);
                await _db.SaveChangesAsync(cancellationToken);
                return true;
            }
            return await _db.WithLockedBillingAsync(workspace.Id, async billing =>
            {
                // The lock may have cleared what was loaded: load the team again, inside the lock's transaction.
                var locked = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
                locked.EnsureCanDelete(request.AccountId);
                if (billing.HasLiveSubscription && !billing.CancelAtPeriodEnd)
                    throw SubscriptionActive();
                await _checkouts.CloseAsync(billing, cancellationToken);
                locked.Delete(request.AccountId, Now);
                await Joining.TeamJoining.CloseAsync(_db, locked.Id, Now, cancellationToken);
                await _db.SaveChangesAsync(cancellationToken);
                return true;
            }, cancellationToken);
        }, cancellationToken);

    private static DomainException SubscriptionActive() => DomainException.Conflict("subscription-active",
        "This team has a subscription. Cancel it on the Billing page before deleting the team.");

    public Task Handle(LeaveWorkspaceCommand request, CancellationToken cancellationToken) =>
        MutateAsync(request.WorkspaceRef, request.AccountId, w => w.Leave(request.AccountId, Now), cancellationToken);

    public Task Handle(RemoveMemberCommand request, CancellationToken cancellationToken) =>
        MutateAsync(request.WorkspaceRef, request.AccountId,
            w => w.RemoveMember(request.AccountId, request.TargetAccountId, Now), cancellationToken);

    public Task<WorkspaceDto> Handle(TransferOwnershipCommand request, CancellationToken cancellationToken) =>
        _db.RetryTransactionAsync(async (_, ct) =>
        {
            await _db.LockAccountAsync(request.TargetAccountId, ct);
            var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, ct);
            var entitlements = await _entitlements.ForAsync(workspace, ct);
            var owned = workspace.FindMember(request.TargetAccountId)?.Role == WorkspaceRole.Owner;
            workspace.TransferOwnership(request.AccountId, request.TargetAccountId, entitlements.Caps, Now);
            if (!owned)
                await _db.EnsureMayOwnAsync(_entitlements, entitlements, request.TargetAccountId, ct);
            await _db.SaveChangesAsync(ct);
            return WorkspaceDto.From(workspace, request.AccountId);
        }, cancellationToken);

    public Task<MemberDto> Handle(ChangeMemberRoleCommand request, CancellationToken cancellationToken) =>
        _db.RetryTransactionAsync(async (_, ct) =>
        {
            if (request.Role == WorkspaceRole.Owner)
                await _db.LockAccountAsync(request.TargetAccountId, ct);
            var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, ct);
            var entitlements = await _entitlements.ForAsync(workspace, ct);
            var owned = workspace.FindMember(request.TargetAccountId)?.Role == WorkspaceRole.Owner;
            workspace.ChangeRole(request.AccountId, request.TargetAccountId, request.Role, entitlements.Caps, Now);
            if (!owned && request.Role == WorkspaceRole.Owner)
                await _db.EnsureMayOwnAsync(_entitlements, entitlements, request.TargetAccountId, ct);
            await _db.SaveChangesAsync(ct);

            var member = workspace.RequireMember(request.TargetAccountId);
            var account = await _db.Accounts.AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == member.AccountId, ct);
            return new MemberDto(member.AccountId, account?.Name ?? string.Empty, account?.Email ?? string.Empty,
                member.Role, member.Role.IsBillable(), member.JoinedAt, member.AccountId == request.AccountId,
                account?.LastActiveAt);
        }, cancellationToken);

    private Task MutateAsync(string workspaceRef, string accountId, Action<Workspace> change, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var workspace = await _db.GetForMemberAsync(workspaceRef, accountId, cancellationToken);
            change(workspace);
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
}
