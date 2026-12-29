using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Domain.Entitlements;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Entitlements;

/// <summary>
/// An installation membership is the upper bound on local authority. An instance operator can admit
/// a member or reduce that member's role here, never add a workspace member or promote an Accounts
/// viewer into a billable seat. An explicit denial takes precedence over static admission.
/// </summary>
public sealed class InstanceMembership
{
    private readonly string _subject;
    private readonly string _accountId;
    private readonly Dictionary<(string Target, string Scope), OperatorDecision> _decisions;

    public const string Prefix = "instance-member:";
    public static string Scope(string instance, string accountId) => $"{Prefix}{instance}:{accountId}";

    private InstanceMembership(string subject, string accountId, List<OperatorDecision> decisions)
    {
        _subject = subject;
        _accountId = accountId;
        _decisions = decisions.ToDictionary(d => (d.Target, d.Scope));
    }

    public static async Task<InstanceMembership> LoadAsync(IAccountsDbContext db, string accountId,
        IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var sub = await db.Accounts.AsNoTracking().Where(a => a.Id == accountId && a.DeletedAt == null)
            .Select(a => a.Sub).SingleOrDefaultAsync(ct);
        var suffix = ":" + accountId;
        var decisions = await db.OperatorDecisions.AsNoTracking().Where(d =>
            ids.Contains(d.Target) && d.Scope.StartsWith(Prefix) && d.Scope.EndsWith(suffix) && d.ReplacedAt == null)
            .ToListAsync(ct);
        return new InstanceMembership(sub ?? "", accountId, decisions);
    }

    /// <summary>Private discovery and pricing are limited to actual admissions for this member.</summary>
    public static async Task<HashSet<string>> AdmittedAsync(IAccountsDbContext db, ProductCatalog catalog,
        string accountId, CancellationToken ct, string? workspaceId = null)
    {
        var members = await (from m in db.Members.AsNoTracking()
                             join w in db.Workspaces on m.WorkspaceId equals w.Id
                             where m.AccountId == accountId && w.DeletedAt == null &&
                                   (workspaceId == null || w.Id == workspaceId)
                             select m).ToListAsync(ct);
        var policy = await LoadAsync(db, accountId, members.Select(m => m.WorkspaceId).ToArray(), ct);
        return catalog.Products.Values.Where(p => members.Any(m =>
                policy.Role(p, m.WorkspaceId, m.Role, m.JoinedAt) != null))
            .Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Apply the same membership rules to one page of potential recipients using two reads.</summary>
    public static async Task<HashSet<string>> AdmittedAccountsAsync(IAccountsDbContext db, CatalogProduct instance,
        IReadOnlyDictionary<string, string> subjects, CancellationToken ct)
    {
        var ids = subjects.Keys.ToArray();
        if (ids.Length == 0) return [];
        var memberships = await (from m in db.Members.AsNoTracking()
                                 join w in db.Workspaces on m.WorkspaceId equals w.Id
                                 where ids.Contains(m.AccountId) && w.DeletedAt == null
                                 select m).ToListAsync(ct);
        var scopes = ids.Select(id => Scope(instance.Key, id)).ToArray();
        var decisions = (await db.OperatorDecisions.AsNoTracking()
            .Where(d => scopes.Contains(d.Scope) && d.ReplacedAt == null).ToListAsync(ct)).ToLookup(d => d.Scope);
        return memberships.GroupBy(m => m.AccountId).Where(group =>
        {
            var policy = new InstanceMembership(subjects[group.Key], group.Key, decisions[Scope(instance.Key, group.Key)].ToList());
            return group.Any(m => policy.Role(instance, m.WorkspaceId, m.Role, m.JoinedAt) != null);
        }).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Batch the workspace-facing service check, including private teams with no admitted member.</summary>
    public static async Task<HashSet<string>> VisibleWorkspacesAsync(IAccountsDbContext db, CatalogProduct instance,
        IReadOnlyList<Workspace> workspaces, CancellationToken ct)
    {
        var ids = workspaces.Select(w => w.Id).ToArray();
        var subjects = await (from m in db.Members.AsNoTracking()
                              join a in db.Accounts on m.AccountId equals a.Id
                              where ids.Contains(m.WorkspaceId) && a.DeletedAt == null
                              select new { a.Id, a.Sub }).Distinct().ToDictionaryAsync(a => a.Id, a => a.Sub, ct);
        var prefix = Scope(instance.Key, "");
        var decisions = await db.OperatorDecisions.AsNoTracking()
            .Where(d => ids.Contains(d.Target) && d.ReplacedAt == null && d.Scope.StartsWith(prefix))
            .ToListAsync(ct);
        var policies = subjects.ToDictionary(s => s.Key, s => new InstanceMembership(s.Value, s.Key,
            decisions.Where(d => d.Scope == prefix + s.Key).ToList()));
        return workspaces.Where(w => w.IsDeleted || w.Members.Any(m =>
                policies.GetValueOrDefault(m.AccountId)?.Role(instance, w.Id, m.Role, m.JoinedAt) != null))
            .Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
    }

    public string? RequestState(string instance, string workspaceId, DateTime joinedAt)
    {
        var decision = _decisions.GetValueOrDefault((workspaceId, Scope(instance, _accountId)));
        return decision?.Action switch
        {
            "deny" => "denied",
            "pending" when decision.CreatedAt >= joinedAt => "pending",
            _ => null
        };
    }

    public WorkspaceRole? Role(CatalogProduct instance, string workspaceId, WorkspaceRole shared, DateTime joinedAt) =>
        EffectiveRole(instance, _subject, shared, joinedAt,
            _decisions.GetValueOrDefault((workspaceId, Scope(instance.Key, _accountId))));

    internal static WorkspaceRole? EffectiveRole(CatalogProduct instance, string subject, WorkspaceRole shared,
        DateTime joinedAt, OperatorDecision? decision) =>
        EffectiveRole(instance, subject, shared, joinedAt, decision?.Action, decision?.Profile, decision?.CreatedAt);

    /// <summary>Apply the same rule to a projection read under the commerce transaction's row locks.</summary>
    public static WorkspaceRole? EffectiveRole(CatalogProduct instance, string subject, WorkspaceRole shared,
        DateTime joinedAt, string? action, string? profile, DateTime? decidedAt)
    {
        if (subject.Length == 0 || instance.CommerceState == "retired") return null;
        if (action == "deny") return null;
        if (action == "allow" && decidedAt >= joinedAt)
        {
            var limited = profile switch
            {
                "viewer" => WorkspaceRole.Viewer,
                "member" => WorkspaceRole.Member,
                "admin" => WorkspaceRole.Admin,
                _ => shared
            };
            return limited > shared ? limited : shared;
        }
        return instance.Admits(subject) ? shared : null;
    }
}

public sealed record RequestAdmission(Guid RequestId, string InstanceId, string WorkspaceId);
public sealed record PendingAdmission(Guid RequestId, string WorkspaceId, string Subject, DateTime RequestedAt, string WorkspaceKind);
public sealed record InstanceAccess(string Id, string Name, string State, string? Role, bool Operator);

public sealed record InstanceMemberDecision(Guid RequestId, string InstanceId, string WorkspaceId,
    string Subject, string Action, string Reason, string? Role = null, Guid? PendingRequestId = null);
