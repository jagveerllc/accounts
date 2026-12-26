using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Domain.Workspaces;
using Accounts.Application.Profiles;
using FluentValidation;
using MediatR;

namespace Accounts.Application.Workspaces;

/// <summary>Renames a workspace. Owners and Admins. Its handle is changed on its profile (<c>ChangeHandleCommand</c>).</summary>
public sealed record UpdateWorkspaceCommand(string AccountId, string WorkspaceRef, string Name) : IRequest<WorkspaceDto>;

public sealed class UpdateWorkspaceCommandValidator : AbstractValidator<UpdateWorkspaceCommand>
{
    public UpdateWorkspaceCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.Name).NotEmpty().MaximumLength(Workspace.NameMaxLength);
    }
}

public sealed class UpdateWorkspaceCommandHandler : IRequestHandler<UpdateWorkspaceCommand, WorkspaceDto>
{
    private readonly IAccountsDbContext _db;
    private readonly TimeProvider _time;

    public UpdateWorkspaceCommandHandler(IAccountsDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public Task<WorkspaceDto> Handle(UpdateWorkspaceCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
            await _db.RequireVisibleAsync(workspace.Id, workspace.Id, cancellationToken);
            if (request.Name.Trim() != workspace.Name)
                workspace.Rename(request.AccountId, request.Name, _time.GetUtcNow().UtcDateTime);
            await _db.SaveChangesAsync(cancellationToken);
            return WorkspaceDto.From(workspace, request.AccountId);
        }, cancellationToken);
}
