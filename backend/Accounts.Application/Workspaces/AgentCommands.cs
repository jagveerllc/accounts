using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Application.WorkspaceService;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using Accounts.Application.Profiles;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Accounts.Application.Workspaces;

/// <summary>
/// An Owner or Admin renames a product's agent in their Team, or makes it a Member or Viewer (<c>member</c>,
/// <c>viewer</c>). The rules are the workspace service API's: raising a Viewer to Member needs the agent's product
/// to include <c>agent_members</c> and a free seat; lowering and renaming always work.
/// </summary>
public sealed record ChangeTeamAgentCommand(string AccountId, string WorkspaceRef, string AgentId, string? Role, string? Name)
    : IRequest<AgentDto>;

/// <summary>
/// An Owner or Admin removes a product's agent from their Team. Removing one that is already gone succeeds. The
/// product stops the agent's access when it next reads the Team's state.
/// </summary>
public sealed record RemoveTeamAgentCommand(string AccountId, string WorkspaceRef, string AgentId) : IRequest;

public sealed class ChangeTeamAgentCommandValidator : AbstractValidator<ChangeTeamAgentCommand>
{
    public ChangeTeamAgentCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.AgentId).NotEmpty().MaximumLength(64);
        RuleFor(c => c).Must(c => c.Role is not null || c.Name is not null)
            .WithName("body").WithMessage("Give a role or a name to change.");
    }
}

public sealed class RemoveTeamAgentCommandValidator : AbstractValidator<RemoveTeamAgentCommand>
{
    public RemoveTeamAgentCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.AgentId).NotEmpty().MaximumLength(64);
    }
}

/// <summary>
/// Agent changes from the account center. Agents are created only by their product; here an Owner or Admin of the
/// Team changes or removes any product's agent. People who aren't members get <c>workspace-not-found</c>, as
/// everywhere in the account center. Each change runs from fresh state and retries when the workspace changed
/// concurrently (<see cref="Workspace.Version"/>), so a raise here and a product's create can't both take the last
/// seat. Like every agent change, it doesn't touch the <c>workspaces</c> claim.
/// </summary>
public sealed class TeamAgentCommandHandlers :
    IRequestHandler<ChangeTeamAgentCommand, AgentDto>,
    IRequestHandler<RemoveTeamAgentCommand>
{
    private readonly IAccountsDbContext _db;
    private readonly EntitlementService _entitlements;
    private readonly ProductCatalog _catalog;
    private readonly TimeProvider _time;
    private readonly ILogger<TeamAgentCommandHandlers> _logger;

    public TeamAgentCommandHandlers(
        IAccountsDbContext db, EntitlementService entitlements, ProductCatalog catalog, TimeProvider time,
        ILogger<TeamAgentCommandHandlers> logger)
    {
        _db = db;
        _entitlements = entitlements;
        _catalog = catalog;
        _time = time;
        _logger = logger;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public Task<AgentDto> Handle(ChangeTeamAgentCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
            workspace.EnsureCanManageAgents(request.AccountId);
            var agent = Find(workspace, request.AgentId)
                ?? throw DomainException.NotFound("agent-not-found", "Agent not found.");
            await _entitlements.RequireManagerAsync(agent.Product, workspace.RequireMember(request.AccountId), cancellationToken);
            WorkspaceRole? role = request.Role is null ? null : AgentCommandHandlers.ParseRole(request.Role);
            var entitlements = await _entitlements.ForAsync(workspace, cancellationToken);

            if (role != WorkspaceRole.Viewer || request.Name != null)
                await _db.RequireVisibleAsync(workspace.Id, agent.Id, cancellationToken);
            var before = agent.Role;
            AgentCommandHandlers.ChangeAgent(workspace, request.AccountId, agent, role, request.Name, entitlements, Now);
            await _db.SaveChangesAsync(cancellationToken);
            if (before != agent.Role)
                _logger.LogInformation("Agent {AgentId} of workspace {WorkspaceId} is now a {Role} (account center)",
                    agent.Id, workspace.Id, agent.Role);
            return (await AgentViews.BuildAsync(_db, _catalog, workspace, [agent], cancellationToken))[0];
        }, cancellationToken);

    public Task Handle(RemoveTeamAgentCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
            workspace.EnsureCanManageAgents(request.AccountId);
            if (Find(workspace, request.AgentId) is not { } agent) return true;
            await _entitlements.RequireManagerAsync(agent.Product, workspace.RequireMember(request.AccountId), cancellationToken);
            if (!workspace.RemoveAgent(agent.Product, agent.Id, Now, request.AccountId))
                return true;
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Agent {AgentId} ({Product}) removed from workspace {WorkspaceId} (account center)",
                agent.Id, agent.Product, workspace.Id);
            return true;
        }, cancellationToken);

    /// <summary>Any product's agent: the account center shows them all, and the agent says which product it is.</summary>
    private static WorkspaceAgent? Find(Workspace workspace, string agentId)
    {
        var id = (agentId ?? string.Empty).Trim().ToLowerInvariant();
        return workspace.Agents.FirstOrDefault(a => a.Id == id);
    }
}
