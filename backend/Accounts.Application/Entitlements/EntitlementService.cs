using Accounts.Application.Catalog;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using Accounts.Domain.Entitlements;
using Accounts.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Entitlements;

/// <summary>Computes entitlements for loaded workspaces, fetching their plans.</summary>
public sealed class EntitlementService
{
    private readonly ProductCatalog _catalog;
    private readonly IWorkspacePlanSource _plans;

    private readonly IAccountsDbContext? _db;
    private readonly TimeProvider _clock;

    public EntitlementService(ProductCatalog catalog, IWorkspacePlanSource plans,
        IAccountsDbContext? db = null, TimeProvider? clock = null)
    {
        _catalog = catalog;
        _plans = plans;
        _db = db;
        _clock = clock ?? TimeProvider.System;
    }

    internal ProductCatalog Catalog => _catalog;

    internal async Task<WorkspaceRole?> RoleAsync(string instanceId, WorkspaceMember member, CancellationToken ct)
    {
        if (_db == null) return member.Role;
        var instance = _catalog.FindProduct(instanceId);
        if (instance == null) return null;
        var policy = await InstanceMembership.LoadAsync(_db, member.AccountId, [member.WorkspaceId], ct);
        return policy.Role(instance, member.WorkspaceId, member.Role, member.JoinedAt);
    }

    /// <summary>
    /// Refuses a member who may not manage people and agents in this product's instance (403 <c>instance-role</c>).
    /// Without instances the role in the workspace, which the caller has checked, decides.
    /// </summary>
    internal async Task RequireManagerAsync(string instanceId, WorkspaceMember member, CancellationToken ct)
    {
        if (_catalog.HasInstanceBindings && (await RoleAsync(instanceId, member, ct))?.CanManageMembers() != true)
            throw DomainException.Forbidden("instance-role", "An instance manager is required.");
    }

    public async Task<WorkspaceEntitlements> ForAsync(Workspace workspace, CancellationToken cancellationToken)
    {
        return (await ForManyAsync([workspace], cancellationToken))[workspace.Id];
    }

    /// <summary>Entitlements for many loaded workspaces at once (one plan lookup).</summary>
    public async Task<IReadOnlyDictionary<string, WorkspaceEntitlements>> ForManyAsync(
        IReadOnlyCollection<Workspace> workspaces, CancellationToken cancellationToken)
    {
        var ids = workspaces.Select(w => w.Id).Distinct().ToList();
        var plans = await _plans.GetPlansAsync(ids, cancellationToken);
        var (decisions, unlimited) = await DecisionsAsync(ids, cancellationToken);
        return workspaces.DistinctBy(w => w.Id).ToDictionary(w => w.Id, w =>
        {
            var plan = plans.GetValueOrDefault(w.Id);
            var computed = EntitlementCalculator.Compute(_catalog, w.Kind, w.BillableMemberCount, plan);
            if (unlimited.Contains(w.Id)) computed = WithoutLimits.Lift(computed, w.Kind);
            return computed with { Products = Apply(computed.Products, plan, decisions[w.Id]) };
        });
    }

    /// <summary>Product entitlements only (what the claim carries), for many workspaces at once.</summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, ProductEntitlement>>> ProductsForAsync(
        IReadOnlyCollection<string> workspaceIds, CancellationToken cancellationToken)
    {
        var plans = await _plans.GetPlansAsync(workspaceIds, cancellationToken);
        var (decisions, _) = await DecisionsAsync(workspaceIds, cancellationToken);
        return workspaceIds.ToDictionary(id => id, id =>
        {
            var plan = plans.GetValueOrDefault(id);
            return Apply(EntitlementCalculator.ComputeProducts(_catalog,
                plan is { Suspended: true } ? null : plan), plan, decisions[id]);
        });
    }

    private async Task<(ILookup<string, OperatorDecision> Decisions, IReadOnlySet<string> Unlimited)> DecisionsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        if (_db == null || ids.Count == 0)
            return (Array.Empty<OperatorDecision>().ToLookup(d => d.Target), new HashSet<string>());
        var now = _clock.GetUtcNow().UtcDateTime;
        var rows = await _db.OperatorDecisions.AsNoTracking().Where(d => ids.Contains(d.Target) &&
            d.ReplacedAt == null && (d.ExpiresAt == null || d.ExpiresAt > now) &&
            (d.Action == "grant" || d.Action == "suspend")).ToListAsync(ct);
        var unlimited = await _db.WithoutLimitsAsync(ids, ct);
        foreach (var id in unlimited)
        {
            foreach (var product in _catalog.Products.Keys)
            {
                var made = rows.Find(d => d.Target == id && d.Scope == product);
                if (made != null) rows.Remove(made);
                if (WithoutLimits.Decision(_catalog, product, id, made, now) is { } counts) rows.Add(counts);
            }
        }
        return (rows.ToLookup(d => d.Target), unlimited);
    }

    // Manual access never creates purchased seats, meter credit or proof of payment.
    private IReadOnlyDictionary<string, ProductEntitlement> Apply(
        IReadOnlyDictionary<string, ProductEntitlement> existing, WorkspacePlan? plan,
        IEnumerable<OperatorDecision> decisions)
    {
        var result = new Dictionary<string, ProductEntitlement>(existing, StringComparer.Ordinal);
        foreach (var row in decisions)
        {
            if (row.Action == "suspend") continue;
            var purchased = plan is { Suspended: false } && plan.ProductTiers.ContainsKey(row.Scope);
            if ((purchased && !row.Override) || row.Profile is not { } key ||
                _catalog.FindProduct(row.Scope) is not { } product || product.Tiers.GetValueOrDefault(key) is not { } profile) continue;
            bool Allowed(string feature) => !product.PaidFeatures.Contains(feature) ||
                purchased && existing.TryGetValue(row.Scope, out var paid) && paid.Features.Contains(feature);
            result[row.Scope] = new ProductEntitlement(row.Scope, key,
                profile.Features.Where(Allowed).ToArray(), WithoutLimits.Limits(row, profile.Limits))
            {
                GrantEnds = row.ExpiresAt
            };
        }
        foreach (var hold in decisions.Where(row => row.Action == "suspend"))
            result.Remove(OperatorAccess.SuspendedProduct(hold.Scope));
        foreach (var instance in _catalog.Products.Values.Where(p => p.Suspended))
            result.Remove(instance.Key);
        return result;
    }
}
