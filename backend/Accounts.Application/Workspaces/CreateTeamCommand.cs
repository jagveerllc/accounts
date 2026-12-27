using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Application.Profiles;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Workspaces;

/// <summary>
/// Creates a Team with the caller as its Owner. Its <see cref="Slug"/> is its handle from the start. Without one, it is derived
/// from the name and made unique; a chosen one that is taken is a conflict.
/// </summary>
public sealed record CreateTeamCommand(string AccountId, string Name, string? Slug) : IRequest<WorkspaceDto>;

public sealed class CreateTeamCommandValidator : AbstractValidator<CreateTeamCommand>
{
    public CreateTeamCommandValidator()
    {
        RuleFor(c => c.Name).NotEmpty().MaximumLength(Workspace.NameMaxLength);
    }
}

public sealed class CreateTeamCommandHandler : IRequestHandler<CreateTeamCommand, WorkspaceDto>
{
    private readonly IAccountsDbContext _db;
    private readonly EntitlementService _entitlements;
    private readonly Handles _handles;
    private readonly TimeProvider _time;

    public CreateTeamCommandHandler(IAccountsDbContext db, EntitlementService entitlements, Handles handles, TimeProvider time)
    {
        _db = db;
        _entitlements = entitlements;
        _handles = handles;
        _time = time;
    }

    public Task<WorkspaceDto> Handle(CreateTeamCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(attempt => _db.InTransactionAsync(async ct =>
        {
            _db.ClearChanges();
            // One new Team of a person at a time, so that each counts the ones before it.
            await _db.LockLiveAccountAsync(request.AccountId, ct);
            var account = await _db.Accounts.FirstOrDefaultAsync(a => a.Id == request.AccountId, ct)
                ?? throw DomainException.NotFound("account-not-found", "Account not found.");
            var now = _time.GetUtcNow().UtcDateTime;
            await _db.EnsureMayCreateTeamAsync(_entitlements, account.Id, now, ct);
            var personalId = await _db.Workspaces.Where(w => w.Kind == WorkspaceKind.Personal && w.DeletedAt == null &&
                w.Members.Any(m => m.AccountId == account.Id)).Select(w => w.Id).SingleAsync(ct);
            await _db.RequireVisibleAsync(personalId, personalId, ct);
            var slug = string.IsNullOrEmpty(request.Slug)
                ? await _handles.SuggestAsync(request.Name, attempt, ct)
                : request.Slug;
            var team = Workspace.CreateTeam(account, request.Name, slug, now);
            await _handles.TakeAsync(team.Id, slug, account.Sub, ct);
            _db.Workspaces.Add(team);
            await _db.SaveChangesAsync(ct);
            return WorkspaceDto.From(team, account.Id);
        }, cancellationToken), cancellationToken);
}
