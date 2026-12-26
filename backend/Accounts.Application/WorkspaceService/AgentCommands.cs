using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Application.Profiles;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Accounts.Application.WorkspaceService;

/// <summary>An agent after a change, with the workspace's seats and members as they are now.</summary>
public sealed record AgentChangeDto(AgentState Agent, SeatsState Seats, MembersState Members);

/// <param name="Created">False when the agent already existed (the same product and <c>agentRef</c>).</param>
public sealed record CreateAgentResult(AgentChangeDto Change, bool Created);

/// <summary>
/// A product adds its agent to a Team, on behalf of <paramref name="ActorSub"/> (an Owner or Admin). The product's
/// entitlements must include <c>agent_members</c>; the agent counts against the members limit, and as a Member
/// against the seats. Asking again for the same <paramref name="AgentRef"/> answers the existing agent unchanged. Without a
/// <paramref name="Handle"/> nothing about the agent is public.
/// </summary>
public sealed record CreateAgentCommand(
    string Product, string WorkspaceId, string ActorSub, string AgentRef, string Name, string? Handle, string? Role) : IRequest<CreateAgentResult>;

/// <summary>Changes a product's agent's name, handle or role (raising a Viewer to Member needs <c>agent_members</c> and a seat).</summary>
public sealed record UpdateAgentCommand(
    string Product, string WorkspaceId, string AgentId, string ActorSub, string? Role, string? Name, string? Handle) : IRequest<AgentChangeDto>;

/// <summary>
/// Removes a product's agent. Without <paramref name="ActorSub"/> the product removes it on its own authority (it
/// may always remove its own agents); with one, that person must be an Owner or Admin. Removing an agent that is
/// already gone, or one of a deleted Team, succeeds.
/// </summary>
public sealed record RemoveAgentCommand(string Product, string WorkspaceId, string AgentId, string? ActorSub) : IRequest;

public sealed class CreateAgentCommandValidator : AbstractValidator<CreateAgentCommand>
{
    public CreateAgentCommandValidator()
    {
        RuleFor(c => c.WorkspaceId).NotEmpty().MaximumLength(64);
        RuleFor(c => c.ActorSub).NotEmpty().MaximumLength(255);
        RuleFor(c => c.AgentRef).NotEmpty().MaximumLength(WorkspaceAgent.AgentRefMaxLength)
            .Must(r => r.All(ch => ch is > ' ' and <= '~')).WithMessage("agentRef is printable ASCII without spaces.");
        RuleFor(c => c.Name).NotNull();
    }
}

public sealed class UpdateAgentCommandValidator : AbstractValidator<UpdateAgentCommand>
{
    public UpdateAgentCommandValidator()
    {
        RuleFor(c => c.WorkspaceId).NotEmpty().MaximumLength(64);
        RuleFor(c => c.AgentId).NotEmpty().MaximumLength(64);
        RuleFor(c => c.ActorSub).NotEmpty().MaximumLength(255);
        RuleFor(c => c).Must(c => c.Role is not null || c.Name is not null || c.Handle is not null)
            .WithName("body").WithMessage("Give a role, a name or a handle to change.");
    }
}

public sealed class RemoveAgentCommandValidator : AbstractValidator<RemoveAgentCommand>
{
    public RemoveAgentCommandValidator()
    {
        RuleFor(c => c.WorkspaceId).NotEmpty().MaximumLength(64);
        RuleFor(c => c.AgentId).NotEmpty().MaximumLength(64);
        RuleFor(c => c.ActorSub).MaximumLength(255);
    }
}

/// <summary>
/// Agent writes. Each runs from fresh state and retries when the workspace changed concurrently: every change raises
/// <see cref="Workspace.Version"/>, so two creates that both saw the last free seat can't both be saved, and the
/// one retried sees the seat taken. A create that lost to the same <c>agentRef</c> (unique index) answers the
/// existing agent.
/// </summary>
public sealed class AgentCommandHandlers :
    IRequestHandler<CreateAgentCommand, CreateAgentResult>,
    IRequestHandler<UpdateAgentCommand, AgentChangeDto>,
    IRequestHandler<RemoveAgentCommand>
{
    private readonly IAccountsDbContext _db;
    private readonly EntitlementService _entitlements;
    private readonly Handles _handles;
    private readonly TimeProvider _time;
    private readonly ILogger<AgentCommandHandlers> _logger;

    public AgentCommandHandlers(
        IAccountsDbContext db, EntitlementService entitlements, Handles handles, TimeProvider time, ILogger<AgentCommandHandlers> logger)
    {
        _db = db;
        _entitlements = entitlements;
        _handles = handles;
        _time = time;
        _logger = logger;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public Task<CreateAgentResult> Handle(CreateAgentCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var workspace = await LiveWorkspaceAsync(request.WorkspaceId, cancellationToken);
            var actor = await AccountIdAsync(request.ActorSub, cancellationToken);
            await EnsureManagerAsync(workspace, actor, request.Product, cancellationToken);
            var role = ParseRole(request.Role);
            var entitlements = await _entitlements.ForAsync(workspace, cancellationToken);
            RequireAgentMembers(workspace, request.Product, entitlements);

            var agentRef = request.AgentRef.Trim();
            var existing = workspace.FindAgentByRef(request.Product, agentRef);
            await _db.RequireVisibleAsync(workspace.Id, existing?.Id ?? workspace.Id, cancellationToken);
            if (existing is not null)
                return new CreateAgentResult(Change(workspace, existing, entitlements), Created: false);

            var agent = workspace.AddAgent(actor!, request.Product, agentRef, request.Name, role, request.ActorSub,
                entitlements.Caps, Now, actorProduct: request.Product);
            await ChangeHandleAsync(workspace, agent, request.Handle, request.ActorSub, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Agent {AgentId} ({Product}, {Role}) added to workspace {WorkspaceId}",
                agent.Id, agent.Product, agent.Role, workspace.Id);
            return new CreateAgentResult(Change(workspace, agent, entitlements), Created: true);
        }, cancellationToken);

    public Task<AgentChangeDto> Handle(UpdateAgentCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var workspace = await LiveWorkspaceAsync(request.WorkspaceId, cancellationToken);
            var actor = await AccountIdAsync(request.ActorSub, cancellationToken);
            await EnsureManagerAsync(workspace, actor, request.Product, cancellationToken);
            var agent = workspace.FindAgent(request.Product, request.AgentId.Trim().ToLowerInvariant())
                ?? throw AgentNotFound();
            WorkspaceRole? role = request.Role is null ? null : ParseRole(request.Role);
            var entitlements = await _entitlements.ForAsync(workspace, cancellationToken);

            if (role != WorkspaceRole.Viewer || request.Name != null || request.Handle != null)
                await _db.RequireVisibleAsync(workspace.Id, agent.Id, cancellationToken);
            var before = agent.Role;
            ChangeAgent(workspace, actor!, agent, role, request.Name, entitlements, Now, actorProduct: request.Product);
            await ChangeHandleAsync(workspace, agent, request.Handle, request.ActorSub, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
            if (before != agent.Role)
                _logger.LogInformation("Agent {AgentId} of workspace {WorkspaceId} is now a {Role}", agent.Id, workspace.Id, agent.Role);
            return Change(workspace, agent, entitlements);
        }, cancellationToken);

    public Task Handle(RemoveAgentCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var workspaces = await WorkspaceStates.LoadAsync(_db, [request.WorkspaceId], tracked: true, cancellationToken);
            var workspace = workspaces.Count == 1 ? workspaces[0] : throw Workspace.NotFound();
            if (workspace.IsDeleted)
                return true; // deleting the Team removed its agents
            string? actor = null;
            if (!string.IsNullOrWhiteSpace(request.ActorSub))
            {
                actor = await AccountIdAsync(request.ActorSub, cancellationToken);
                await EnsureManagerAsync(workspace, actor, request.Product, cancellationToken);
            }
            var agentId = request.AgentId.Trim().ToLowerInvariant();
            if (!workspace.RemoveAgent(request.Product, agentId, Now, actor, request.Product))
                return true;
            await _db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Agent {AgentId} ({Product}) removed from workspace {WorkspaceId}",
                agentId, request.Product, workspace.Id);
            return true;
        }, cancellationToken);

    private async Task ChangeHandleAsync(Workspace workspace, WorkspaceAgent agent, string? handle, string actorSub, CancellationToken ct)
    {
        if (handle is null || handle == agent.Handle)
            return;
        await _handles.TakeAsync(agent.Id, handle, actorSub, ct);
        workspace.ChangeAgentHandle(agent, handle, Now);
    }

    private async Task EnsureManagerAsync(Workspace workspace, string? actor, string product, CancellationToken ct)
    {
        workspace.EnsureCanManageAgents(actor);
        await _entitlements.RequireManagerAsync(product, workspace.RequireMember(actor!), ct);
    }

    /// <summary>A workspace that exists and isn't deleted, tracked; anything else is 404 <c>workspace-not-found</c>.</summary>
    private async Task<Workspace> LiveWorkspaceAsync(string workspaceId, CancellationToken cancellationToken)
    {
        var workspaces = await WorkspaceStates.LoadAsync(_db, [workspaceId], tracked: true, cancellationToken);
        return workspaces is [{ IsDeleted: false } workspace] ? workspace : throw Workspace.NotFound();
    }

    /// <summary>The account of <paramref name="sub"/>, or null when there is none (then it is no member).</summary>
    private Task<string?> AccountIdAsync(string sub, CancellationToken cancellationToken) =>
        _db.Accounts.AsNoTracking().Where(a => a.Sub == sub.Trim() && a.DeletedAt == null).Select(a => (string?)a.Id).FirstOrDefaultAsync(cancellationToken);

    /// <summary>The API's agent roles: <c>member</c> or <c>viewer</c>, case-insensitive. Anything else is 400 <c>invalid-role</c>.</summary>
    public static WorkspaceRole ParseRole(string? role) =>
        (role ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "member" => WorkspaceRole.Member,
            "viewer" => WorkspaceRole.Viewer,
            _ => throw DomainException.Invalid("invalid-role", "An agent's role is member or viewer.")
        };

    /// <summary>
    /// The one way an agent is renamed or given a role, for the products (this API) and the account center alike.
    /// Raising a Viewer to Member needs the agent's product to include <c>agent_members</c>, then a free seat
    /// (<see cref="Workspace.ChangeAgent"/>); lowering to Viewer and renaming never need either, so a downgraded
    /// Team can still clean up. The caller has checked the actor (<see cref="Workspace.EnsureCanManageAgents"/>).
    /// </summary>
    internal static void ChangeAgent(
        Workspace workspace, string actorAccountId, WorkspaceAgent agent, WorkspaceRole? role, string? name,
        WorkspaceEntitlements entitlements, DateTime now, string? actorProduct = null)
    {
        if (role is { } raised && raised.IsBillable() && !agent.Role.IsBillable())
            RequireAgentMembers(workspace, agent.Product, entitlements);
        workspace.ChangeAgent(actorAccountId, agent.Product, agent.Id, role, name, entitlements.Caps, now, actorProduct);
    }

    private static void RequireAgentMembers(Workspace workspace, string product, WorkspaceEntitlements entitlements)
    {
        if (entitlements.Products.TryGetValue(product, out var included) &&
            included.Features.Contains(EntitlementCalculator.AgentMembersFeature))
            return;
        throw new FeatureNotIncludedException(workspace.Id, product, EntitlementCalculator.AgentMembersFeature,
            "This workspace's plan doesn't include agents. Upgrade the team's plan to add agents or make them Members.");
    }

    private static DomainException AgentNotFound() => DomainException.NotFound("agent-not-found", "Agent not found.");

    private static AgentChangeDto Change(Workspace workspace, WorkspaceAgent agent, WorkspaceEntitlements entitlements) =>
        new(AgentState.From(agent), WorkspaceStates.Seats(workspace, entitlements), WorkspaceStates.Members(workspace, entitlements));
}
