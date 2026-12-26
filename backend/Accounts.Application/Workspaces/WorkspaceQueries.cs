using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Workspaces;

/// <summary>The caller's workspaces, Personal first, then by name.</summary>
public sealed record ListWorkspacesQuery(string AccountId) : IRequest<IReadOnlyList<WorkspaceDto>>;

public sealed class ListWorkspacesQueryHandler : IRequestHandler<ListWorkspacesQuery, IReadOnlyList<WorkspaceDto>>
{
    private readonly IAccountsDbContext _db;

    public ListWorkspacesQueryHandler(IAccountsDbContext db) => _db = db;

    public async Task<IReadOnlyList<WorkspaceDto>> Handle(ListWorkspacesQuery request, CancellationToken cancellationToken)
    {
        var workspaces = await _db.Workspaces.AsNoTracking()
            .Include(w => w.Members)
            .Where(w => w.DeletedAt == null && w.Members.Any(m => m.AccountId == request.AccountId))
            .ToListAsync(cancellationToken);

        return WorkspaceDto.InClaimOrder(workspaces, w => w.Kind, w => w.Name, w => w.Id)
            .Select(w => WorkspaceDto.From(w, request.AccountId))
            .ToList();
    }
}

/// <summary>One workspace by ID or slug, for a member.</summary>
public sealed record GetWorkspaceQuery(string AccountId, string WorkspaceRef) : IRequest<WorkspaceDto>;

public sealed class GetWorkspaceQueryHandler : IRequestHandler<GetWorkspaceQuery, WorkspaceDto>
{
    private readonly IAccountsDbContext _db;

    public GetWorkspaceQueryHandler(IAccountsDbContext db) => _db = db;

    public async Task<WorkspaceDto> Handle(GetWorkspaceQuery request, CancellationToken cancellationToken)
    {
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        return WorkspaceDto.From(workspace, request.AccountId);
    }
}

/// <summary>A workspace's members, by role (Owners first) then name. Any member may list them.</summary>
public sealed record ListMembersQuery(string AccountId, string WorkspaceRef) : IRequest<IReadOnlyList<MemberDto>>;

public sealed class ListMembersQueryHandler : IRequestHandler<ListMembersQuery, IReadOnlyList<MemberDto>>
{
    private readonly IAccountsDbContext _db;

    public ListMembersQueryHandler(IAccountsDbContext db) => _db = db;

    public async Task<IReadOnlyList<MemberDto>> Handle(ListMembersQuery request, CancellationToken cancellationToken)
    {
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        var manager = workspace.RequireMember(request.AccountId).Role.CanManageMembers();
        var ids = workspace.Members.Select(m => m.AccountId).ToList();
        var accounts = await _db.Accounts.AsNoTracking()
            .Where(a => ids.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, cancellationToken);

        return workspace.Members
            .Select(m =>
            {
                var account = accounts.GetValueOrDefault(m.AccountId);
                return new MemberDto(
                    m.AccountId,
                    account?.Name ?? string.Empty,
                    account?.Email ?? string.Empty,
                    m.Role,
                    m.Role.IsBillable(),
                    m.JoinedAt,
                    m.AccountId == request.AccountId,
                    manager ? account?.LastActiveAt : null);
            })
            .OrderBy(m => m.Role)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

/// <summary>
/// A Team's agents (every product's), by role (Members first) then name. Any member may list them, as they may list
/// the people. The products create agents (the workspace service API); Owners and Admins change and remove them in
/// either place.
/// </summary>
public sealed record ListAgentsQuery(string AccountId, string WorkspaceRef) : IRequest<IReadOnlyList<AgentDto>>;

public sealed class ListAgentsQueryHandler : IRequestHandler<ListAgentsQuery, IReadOnlyList<AgentDto>>
{
    private readonly IAccountsDbContext _db;
    private readonly ProductCatalog _catalog;

    public ListAgentsQueryHandler(IAccountsDbContext db, ProductCatalog catalog)
    {
        _db = db;
        _catalog = catalog;
    }

    public async Task<IReadOnlyList<AgentDto>> Handle(ListAgentsQuery request, CancellationToken cancellationToken)
    {
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        var allowed = _catalog.HasInstanceBindings
            ? await InstanceMembership.AdmittedAsync(_db, _catalog, request.AccountId, cancellationToken, workspace.Id)
            : null;
        var agents = workspace.Agents.Where(a => allowed == null || allowed.Contains(a.Product));
        return (await AgentViews.BuildAsync(_db, _catalog, workspace, agents, cancellationToken))
            .OrderBy(a => a.Role)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.Id, StringComparer.Ordinal)
            .ToList();
    }
}

/// <summary>Agents as the account center shows them (<see cref="AgentDto"/>).</summary>
internal static class AgentViews
{
    /// <summary>
    /// The <paramref name="agents"/> of <paramref name="workspace"/> with their product's name and their creator's
    /// name and email, resolved only among the Team's current members.
    /// </summary>
    public static async Task<IReadOnlyList<AgentDto>> BuildAsync(
        IAccountsDbContext db, ProductCatalog catalog, Workspace workspace, IEnumerable<WorkspaceAgent> agents,
        CancellationToken cancellationToken)
    {
        var list = agents.ToList();
        var subs = list.Select(a => a.CreatedBySub).Distinct().ToList();
        var members = workspace.Members.Select(m => m.AccountId).ToList();
        var creators = await db.Accounts.AsNoTracking()
            .Where(a => subs.Contains(a.Sub) && members.Contains(a.Id))
            .ToDictionaryAsync(a => a.Sub, cancellationToken);

        return list
            .Select(a =>
            {
                var creator = creators.GetValueOrDefault(a.CreatedBySub);
                return new AgentDto(
                    a.Id,
                    a.Product,
                    catalog.Products.TryGetValue(a.Product, out var product) ? product.Name : a.Product,
                    a.Name,
                    a.Role,
                    a.Role.IsBillable(),
                    creator?.Name ?? string.Empty,
                    creator?.Email ?? string.Empty,
                    a.CreatedAt);
            })
            .ToList();
    }
}

public sealed class ListAgentsQueryValidator : AbstractValidator<ListAgentsQuery>
{
    public ListAgentsQueryValidator() => RuleFor(q => q.WorkspaceRef).NotEmpty().MaximumLength(64);
}

public sealed class GetWorkspaceQueryValidator : AbstractValidator<GetWorkspaceQuery>
{
    public GetWorkspaceQueryValidator() => RuleFor(q => q.WorkspaceRef).NotEmpty().MaximumLength(64);
}

public sealed class ListMembersQueryValidator : AbstractValidator<ListMembersQuery>
{
    public ListMembersQueryValidator() => RuleFor(q => q.WorkspaceRef).NotEmpty().MaximumLength(64);
}
