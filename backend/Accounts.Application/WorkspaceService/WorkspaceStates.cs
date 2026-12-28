using System.Text.Json.Nodes;
using Accounts.Application.Abstractions;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Application.ClaimSync;
using Accounts.Application.Entitlements;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.WorkspaceService;

/// <summary>A product's agent as the workspace service API shows it. <c>role</c> is lower case, as in the claim.</summary>
public sealed record AgentState(string AgentId, string AgentRef, string Name, string? Handle, string Role, DateTime CreatedAt)
{
    public static AgentState From(WorkspaceAgent agent) =>
        new(agent.Id, agent.AgentRef, agent.Name, agent.Handle, WorkspacesClaimBuilder.Lower(agent.Role), agent.CreatedAt);
}

/// <summary>Seats in use (people and agents with a billable role) and the paid seats, null without a seat cap.</summary>
public sealed record SeatsState(int Used, int? Max);

/// <summary>Members (people and agents) and the members limit, null when unlimited.</summary>
public sealed record MembersState(int Count, int? Max);

/// <summary>
/// What a product needs to know about a workspace right now (the workspace service API). <c>Tier</c>,
/// <c>Features</c> and <c>Limits</c> are what the product's <c>workspaces</c> claim would carry; <c>Tier</c> is null
/// when the workspace doesn't include the product. <c>ValidUntil</c> is the next moment these entitlements change on
/// a schedule (null when nothing is scheduled): after it, a product treats them as Free until it reads them again.
/// </summary>
public sealed record WorkspaceState(
    string WorkspaceId,
    string Slug,
    string Name,
    string Kind,
    bool Deleted,
    long V,
    string? Tier,
    IReadOnlyList<string> Features,
    IReadOnlyDictionary<string, int> Limits,
    DateTime? PaidThrough,
    DateTime? ValidUntil,
    IReadOnlyList<AgentState> Agents,
    SeatsState Seats,
    MembersState Members,
    DateTime CheckedAt)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string> Unlimited { get; init; } = [];
}

public sealed record WorkspaceStatesDto(IReadOnlyList<WorkspaceState> Workspaces, IReadOnlyList<string> Missing);

/// <summary>Builds <see cref="WorkspaceState"/>s for loaded workspaces, a batch at a time.</summary>
public sealed class WorkspaceStates
{
    private readonly IAccountsDbContext _db;
    private readonly EntitlementService _entitlements;
    private readonly BillingOptions _billing;
    private readonly TimeProvider _time;

    public WorkspaceStates(IAccountsDbContext db, EntitlementService entitlements, IOptions<BillingOptions> billing, TimeProvider time)
    {
        _db = db;
        _entitlements = entitlements;
        _billing = billing.Value;
        _time = time;
    }

    /// <summary>The workspaces (deleted ones included) with their members and agents, by ID; unknown IDs are left out.</summary>
    public static async Task<IReadOnlyList<Workspace>> LoadAsync(
        IAccountsDbContext db, IReadOnlyCollection<string> workspaceIds, bool tracked, CancellationToken cancellationToken)
    {
        var ids = workspaceIds.Select(Normalize).Where(id => Ids.IsValid(id, Ids.Workspace)).Distinct().ToList();
        if (ids.Count == 0)
            return [];
        var query = db.Workspaces.Include(w => w.Members).Where(w => ids.Contains(w.Id));
        return await (tracked ? query : query.AsNoTracking()).ToListAsync(cancellationToken);
    }

    internal static DateTime? Earliest(DateTime? paid, DateTime? grant) =>
        grant == null || paid < grant ? paid : grant;

    public static string Normalize(string? workspaceId) => (workspaceId ?? string.Empty).Trim().ToLowerInvariant();

    public async Task<IReadOnlyList<WorkspaceState>> BuildAsync(
        IReadOnlyList<Workspace> workspaces, string product, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (_entitlements.Catalog.HasInstanceBindings && _entitlements.Catalog.FindProduct(product) is { } instance)
        {
            var visible = await InstanceMembership.VisibleWorkspacesAsync(_db, instance, workspaces, cancellationToken);
            workspaces = workspaces.Where(w => visible.Contains(w.Id)).ToList();
        }
        var live = workspaces.Where(w => !w.IsDeleted).ToList();
        var entitlements = await _entitlements.ForManyAsync(live, cancellationToken);
        var ids = live.Select(w => w.Id).ToList();
        // With billing off every workspace is on Free, whatever rows are left from before.
        var billing = _billing.Enabled && ids.Count > 0
            ? await _db.WorkspaceBillings.AsNoTracking().Where(b => ids.Contains(b.WorkspaceId)).ToDictionaryAsync(b => b.WorkspaceId, cancellationToken)
            : new Dictionary<string, WorkspaceBilling>();

        return workspaces
            .Select(w => w.IsDeleted
                ? Deleted(w, now)
                : Live(w, product, entitlements[w.Id], billing.GetValueOrDefault(w.Id), now))
            .ToList();
    }

    public static WorkspaceState Live(Workspace workspace, string product, WorkspaceEntitlements entitlements, WorkspaceBilling? billing, DateTime now)
    {
        var included = entitlements.Products.TryGetValue(product, out var entitlement)
            ? WorkspacesClaimBuilder.ProductEntry(workspace.Kind, entitlement)
            : null;
        return new WorkspaceState(
            workspace.Id,
            workspace.Slug,
            workspace.Name,
            WorkspacesClaimBuilder.Lower(workspace.Kind),
            Deleted: false,
            workspace.ClaimRevision,
            included?.Tier,
            included?.Features ?? [],
            included?.Limits ?? new Dictionary<string, int>(),
            billing?.PaidThrough,
            // Without limits the plan's end changes nothing.
            Earliest(entitlements.UsageUnlimited ? null : ValidUntil(billing, now), entitlement?.GrantEnds),
            workspace.Agents.Where(a => a.Product == product)
                .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id, StringComparer.Ordinal)
                .Select(AgentState.From)
                .ToList(),
            Seats(workspace, entitlements),
            Members(workspace, entitlements),
            now)
        {
            Unlimited = included?.Unlimited ?? []
        };
    }

    /// <summary>A deleted Team: Free, no features, no agents (deletion removed them), nothing in use.</summary>
    private static WorkspaceState Deleted(Workspace workspace, DateTime now) =>
        new(workspace.Id, workspace.Slug, workspace.Name, WorkspacesClaimBuilder.Lower(workspace.Kind), Deleted: true,
            workspace.ClaimRevision, Tiers.Free, [], new Dictionary<string, int>(), null, null, [],
            new SeatsState(0, null), new MembersState(0, null), now);

    public static SeatsState Seats(Workspace workspace, WorkspaceEntitlements entitlements) =>
        new(workspace.BillableMemberCount, entitlements.Caps.MaxSeats);

    public static MembersState Members(Workspace workspace, WorkspaceEntitlements entitlements) =>
        new(workspace.MemberCount, entitlements.Caps.MaxMembers);

    /// <summary>
    /// When the entitlements next change on a schedule, after <paramref name="now"/>: the past-due grace period or
    /// the retained items running out, or a subscription set to cancel reaching its period end (all three
    /// <see cref="WorkspaceBilling.NextEntitlementChangeAt"/>, the moment the billing worker refreshes the claims), or a
    /// pending decrease taking effect. A product treats the entitlements as Free past this moment until it reads them
    /// again, so a cancelled plan keeps its features exactly until it ends, and from then on Accounts says Free too.
    /// </summary>
    public static DateTime? ValidUntil(WorkspaceBilling? billing, DateTime now)
    {
        if (billing is null)
            return null;
        var candidates = new[]
        {
            billing.NextEntitlementChangeAt,
            billing.HasLiveSubscription ? billing.PendingEffectiveAt : null
        };
        var future = candidates.OfType<DateTime>().Where(at => at > now).ToList();
        return future.Count == 0 ? null : future.Min();
    }
}

/// <summary>One workspace's state for the calling product. A deleted Team is answered (<c>deleted: true</c>).</summary>
public sealed record GetWorkspaceStateQuery(string Product, string WorkspaceId) : IRequest<WorkspaceState>;

public sealed class GetWorkspaceStateQueryValidator : AbstractValidator<GetWorkspaceStateQuery>
{
    public GetWorkspaceStateQueryValidator() => RuleFor(q => q.WorkspaceId).NotEmpty().MaximumLength(64);
}

public sealed class GetWorkspaceStateQueryHandler : IRequestHandler<GetWorkspaceStateQuery, WorkspaceState>
{
    private readonly IAccountsDbContext _db;
    private readonly WorkspaceStates _states;

    public GetWorkspaceStateQueryHandler(IAccountsDbContext db, WorkspaceStates states)
    {
        _db = db;
        _states = states;
    }

    public async Task<WorkspaceState> Handle(GetWorkspaceStateQuery request, CancellationToken cancellationToken)
    {
        var workspaces = await WorkspaceStates.LoadAsync(_db, [request.WorkspaceId], tracked: false, cancellationToken);
        if (workspaces.Count == 0)
            throw Workspace.NotFound();
        return (await _states.BuildAsync(workspaces, request.Product, cancellationToken)).SingleOrDefault()
            ?? throw Workspace.NotFound();
    }
}

/// <summary>Up to <see cref="MaxWorkspaces"/> workspaces at once; IDs that were never created come back in <c>missing</c>.</summary>
public sealed record GetWorkspaceStatesQuery(string Product, IReadOnlyList<string> WorkspaceIds) : IRequest<WorkspaceStatesDto>
{
    public const int MaxWorkspaces = 100;
}

public sealed class GetWorkspaceStatesQueryValidator : AbstractValidator<GetWorkspaceStatesQuery>
{
    public GetWorkspaceStatesQueryValidator()
    {
        RuleFor(q => q.WorkspaceIds).NotNull()
            .Must(ids => ids is { Count: >= 1 and <= GetWorkspaceStatesQuery.MaxWorkspaces })
            .WithMessage($"Ask for 1 to {GetWorkspaceStatesQuery.MaxWorkspaces} workspaces at a time.");
        RuleForEach(q => q.WorkspaceIds).NotEmpty().MaximumLength(64);
    }
}

public sealed class GetWorkspaceStatesQueryHandler : IRequestHandler<GetWorkspaceStatesQuery, WorkspaceStatesDto>
{
    private readonly IAccountsDbContext _db;
    private readonly WorkspaceStates _states;

    public GetWorkspaceStatesQueryHandler(IAccountsDbContext db, WorkspaceStates states)
    {
        _db = db;
        _states = states;
    }

    public async Task<WorkspaceStatesDto> Handle(GetWorkspaceStatesQuery request, CancellationToken cancellationToken)
    {
        var requested = request.WorkspaceIds.Select(WorkspaceStates.Normalize).Distinct().ToList();
        var found = (await WorkspaceStates.LoadAsync(_db, requested, tracked: false, cancellationToken))
            .ToDictionary(w => w.Id);
        var ordered = requested.Where(found.ContainsKey).Select(id => found[id]).ToList();
        var states = await _states.BuildAsync(ordered, request.Product, cancellationToken);
        return new WorkspaceStatesDto(states, requested.Except(states.Select(s => s.WorkspaceId)).ToList());
    }
}

/// <summary>
/// An account's workspaces for the calling product: exactly the entries of its <c>workspaces</c> claim (the same
/// builder and serializer, so the same shape, order and cap), each with <c>validUntil</c> added. Products use it when
/// they hold no fresh token for the person (delegated tokens, background refreshes).
/// </summary>
public sealed record GetAccountWorkspacesQuery(string Product, string Sub) : IRequest<JsonObject>;

public sealed class GetAccountWorkspacesQueryValidator : AbstractValidator<GetAccountWorkspacesQuery>
{
    public GetAccountWorkspacesQueryValidator() => RuleFor(q => q.Sub).NotEmpty().MaximumLength(255);
}

public sealed class GetAccountWorkspacesQueryHandler : IRequestHandler<GetAccountWorkspacesQuery, JsonObject>
{
    private readonly IAccountsDbContext _db;
    private readonly WorkspacesClaimBuilder _claims;
    private readonly BillingOptions _billing;
    private readonly TimeProvider _time;

    public GetAccountWorkspacesQueryHandler(
        IAccountsDbContext db, WorkspacesClaimBuilder claims, IOptions<BillingOptions> billing, TimeProvider time)
    {
        _db = db;
        _claims = claims;
        _billing = billing.Value;
        _time = time;
    }

    public async Task<JsonObject> Handle(GetAccountWorkspacesQuery request, CancellationToken cancellationToken)
    {
        var accountId = await _db.Accounts.AsNoTracking()
                            .Where(a => a.Sub == request.Sub && a.DeletedAt == null)
                            .Select(a => a.Id)
                            .FirstOrDefaultAsync(cancellationToken)
                        ?? throw DomainException.NotFound("account-not-found", "No account has this subject.");

        var claim = await _claims.BuildAsync(accountId, cancellationToken);
        var ids = claim.Select(c => c.Id).ToList();
        var billing = _billing.Enabled && ids.Count > 0
            ? await _db.WorkspaceBillings.AsNoTracking().Where(b => ids.Contains(b.WorkspaceId)).ToDictionaryAsync(b => b.WorkspaceId, cancellationToken)
            : new Dictionary<string, WorkspaceBilling>();
        var now = _time.GetUtcNow().UtcDateTime;

        var entries = JsonNode.Parse(WorkspacesClaimBuilder.SerializeFor(request.Product, claim))!.AsArray();
        foreach (var entry in entries.Select(e => e!.AsObject()))
        {
            var id = entry["id"]!.GetValue<string>();
            var validUntil = WorkspaceStates.Earliest(WorkspaceStates.ValidUntil(billing.GetValueOrDefault(id), now),
                claim.Single(c => c.Id == id).GrantEnds?.GetValueOrDefault(request.Product));
            entry["validUntil"] = validUntil is { } at ? JsonValue.Create(at) : null;
        }
        return new JsonObject { ["sub"] = request.Sub, ["workspaces"] = entries };
    }
}
