using System.Globalization;
using Accounts.Application.Abstractions;
using Accounts.Application.Accounts;
using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Domain.Common;
using Accounts.Domain.Entitlements;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Administration;

/// <summary>Limits the delegated surfaces to the same Accounts decisions and audit trail as the existing service.</summary>
public abstract class AccessResource(IAccountsDbContext db, OperatorAccess access, AdminResource description)
    : IAdministrationResource
{
    public AdminResource Description => description;
    protected IAccountsDbContext Database => db;
    protected OperatorAccess Access => access;
    protected const int PageSize = 20;
    protected static DomainException Invalid() =>
        DomainException.Invalid("invalid-decision", "Check the access decision, target and reason.");
    protected static int Start(string? cursor) =>
        cursor == null ? 0 :
        int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= 1_000_000 ? n : throw Invalid();

    protected static AdminPage Page(IEnumerable<AdminItem> results, int offset)
    {
        var rows = results.Take(PageSize + 1).ToArray();
        return new(rows.Take(PageSize).ToArray(),
            rows.Length > PageSize ? (offset + PageSize).ToString(CultureInfo.InvariantCulture) : null);
    }

    protected string[] Allowed(AdministrationGrant grant, params string[] actions) =>
        actions.Where(a => grant.Allows(Description.Id + "." + a)).ToArray();

    public Task<AdminPage> ListAsync(AdministrationGrant grant, string? query, string? cursor, string? view, CancellationToken ct)
    {
        if (!grant.Allows(Description.Id + ".read")) throw AccessReview.Denied();
        return RowsAsync(grant, query?.Trim() ?? "", view, Start(cursor), ct);
    }

    protected abstract Task<AdminPage> RowsAsync(AdministrationGrant grant, string query, string? view, int offset, CancellationToken ct);

    public async Task<AdminReceipt> ExecuteAsync(AdministrationGrant grant, string action, AdminChange change, CancellationToken ct)
    {
        if (!grant.Allows(Description.Id + ".read") || !grant.Allows(Description.Id + "." + action))
            throw AccessReview.Denied();
        if (Description.Actions.SingleOrDefault(a => a.Id == action)?.Accepts(change.Values) != true ||
            change.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(change.Reason) || change.Reason.Length > 500)
            throw Invalid();
        var actor = await db.Accounts.AsNoTracking().Where(a => a.Sub == grant.Subject && a.DeletedAt == null)
            .Select(a => a.Id).SingleOrDefaultAsync(ct) ?? throw AccessReview.Denied();
        var review = new AccessReview(grant, Description.Id, action, change);
        var result = await ApplyAsync(actor, review, action, change, ct);
        return new(result.Id, "applied", "Access decision recorded.", result.Id.ToString("N"));
    }

    protected abstract Task<OperatorDecision> ApplyAsync(string actor, AccessReview review, string action,
        AdminChange change, CancellationToken ct);
}

public sealed class AdmissionResource(IAccountsDbContext db, OperatorAccess access, IOptions<AdmissionOptions> policy)
    : AccessResource(db, access, Definition)
{
    public static AdminResource Definition { get; } = new("admissions", "Installation admissions",
        "Review unregistered subjects. Invitations use exact identity-provider subjects. Closed installations remain closed.",
        [new("subject", "Subject"), new("state", "Status"), new("decision", "Last decision")],
        [
            new("allow", "Allow", "Admit this subject on their next sign-in.", Kind: "approve"),
            new("deny", "Deny", "Deny registration for this subject.", Kind: "reject"),
            new("invite", "Invite", "Authorize a new subject without sending a message.",
                Fields: [new("subject", "Exact subject", "text", true, 255)], Kind: "create")
        ], AdminGroups.People, [new("waiting", "Waiting"), new("decided", "Decided")]);

    protected override async Task<AdminPage> RowsAsync(AdministrationGrant grant, string query, string? view, int offset,
        CancellationToken ct)
    {
        var mode = policy.Value.Admission;
        if (mode is not ("approval" or "invite")) return new([], null);
        var decisions = await Database.OperatorDecisions.AsNoTracking()
            .Where(d => d.Scope == AdmissionOptions.Scope && d.ReplacedAt == null &&
                (view == null || (d.Action == "pending") == (view == "waiting")) &&
                (query == "" || d.Target == query) && !Database.Accounts.Any(a => a.Sub == d.Target))
            .OrderByDescending(d => d.Action == "pending").ThenBy(d => d.CreatedAt).ThenBy(d => d.Id)
            .Skip(offset).Take(PageSize + 1).ToListAsync(ct);
        return Page(decisions.Select(d => new AdminItem(d.Id.ToString("N"), AccessReview.Admission(mode, d.Id),
            new() { ["subject"] = d.Target, ["state"] = d.Action,
                ["decision"] = $"{d.CreatedAt:O} · {d.Actor} · {d.Reason}" }, Allowed(grant, "allow", "deny"))), offset);
    }

    protected override async Task<OperatorDecision> ApplyAsync(string actor, AccessReview review, string action,
        AdminChange change, CancellationToken ct)
    {
        string subject;
        if (action == "invite" && change.ItemId == AccessReview.New)
            subject = change.Values!["subject"];
        else if (action != "invite" && Guid.TryParseExact(change.ItemId, "N", out var id))
        {
            var prior = await Database.OperatorDecisions.AsNoTracking()
                .SingleOrDefaultAsync(d => d.Id == id && d.Scope == AdmissionOptions.Scope, ct) ?? throw Invalid();
            review.Check(AccessReview.Admission(policy.Value.Admission, prior.Id));
            subject = prior.Target;
        }
        else throw Invalid();
        return await Access.AdmitAsync(actor, new(change.RequestId, subject, action == "invite" ? "allow" : action,
            change.Reason), ct, review);
    }
}

public sealed class MembershipResource(IAccountsDbContext db, OperatorAccess access, ProductCatalog catalog)
    : AccessResource(db, access, Definition)
{
    public static AdminResource Definition { get; } = new("members", "Instance admissions",
        "Pending requests appear first. Search by workspace ID for decisions or by workspace ID and account ID for an existing member.",
        [new("account", "Account"), new("instance", "Instance"), new("workspace", "Workspace"), new("membership", "Membership"),
            new("state", "Decision"), new("ceiling", "Role ceiling"), new("subject", "Subject"), new("history", "Last decision")],
        [
            new("allow", "Allow", "Admit an existing member. A ceiling can only reduce team access.",
                Fields: [new("ceiling", "Team role ceiling (admin, member, viewer or blank)", "text", false, 6)], Kind: "approve"),
            new("deny", "Deny", "Block this member in this instance only.", Kind: "reject"),
            new("reset", "Reset", "Restore the configured admission rules for this member.")
        ], AdminGroups.People);

    protected override async Task<AdminPage> RowsAsync(AdministrationGrant grant, string query, string? view, int offset,
        CancellationToken ct)
    {
        var parts = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var workspace = parts.ElementAtOrDefault(0);
        var account = parts.ElementAtOrDefault(1);
        if (parts.Length > 2 || workspace != null && !Ids.IsValid(workspace, Ids.Workspace) ||
            account != null && !Ids.IsValid(account, Ids.Account)) return new([], null);

        var rows = new List<AdminItem>();
        var skip = offset;
        foreach (var instance in grant.MemberInstances.Order(StringComparer.Ordinal))
        {
            var prefix = InstanceMembership.Scope(instance, "");
            var matches = from m in Database.Members.AsNoTracking()
                          join w in Database.Workspaces on m.WorkspaceId equals w.Id
                          join a in Database.Accounts on m.AccountId equals a.Id
                          join prior in Database.OperatorDecisions.Where(d => d.ReplacedAt == null)
                              on new { Target = m.WorkspaceId, Scope = prefix + m.AccountId }
                              equals new { prior.Target, prior.Scope } into history
                          from d in history.DefaultIfEmpty()
                          where a.DeletedAt == null && w.DeletedAt == null &&
                              (workspace == null || w.Id == workspace) &&
                              (account == null ? d != null : m.AccountId == account) &&
                              (d == null || d.Action != "pending" || m.JoinedAt <= d.CreatedAt || account != null)
                          orderby d != null && d.Action == "pending" descending, m.WorkspaceId, m.AccountId
                          select new { Member = m, a.Sub, w.Kind, Decision = d };
            if (skip > 0)
            {
                var count = await matches.CountAsync(ct);
                if (count <= skip) { skip -= count; continue; }
            }
            var page = await matches.Skip(skip).Take(PageSize + 1 - rows.Count).ToListAsync(ct);
            skip = 0;
            foreach (var item in page)
            {
                var m = item.Member;
                var d = item.Decision;
                rows.Add(new($"{m.WorkspaceId}_{m.AccountId}_{instance}", AccessReview.Member(catalog, instance, m, d?.Id),
                    new()
                    {
                        ["instance"] = instance, ["workspace"] = m.WorkspaceId, ["account"] = m.AccountId,
                        ["subject"] = item.Sub, ["membership"] = $"{item.Kind} · {m.Role}",
                        ["state"] = d?.Action ?? "Default", ["ceiling"] = d?.Profile ?? "",
                        ["history"] = d == null ? "" : $"{d.CreatedAt:O} · {d.Actor} · {d.Reason}"
                    }, item.Sub == grant.Subject ? [] : Allowed(grant, "allow", "deny", "reset")));
            }
            if (rows.Count > PageSize) break;
        }
        return Page(rows, offset);
    }

    protected override async Task<OperatorDecision> ApplyAsync(string actor, AccessReview review, string action,
        AdminChange change, CancellationToken ct)
    {
        if (change.ItemId.Split('_', 5) is not ["ws", var w, "acc", var a, var instance] ||
            !review.Grant.MemberInstances.Contains(instance)) throw AccessReview.Denied();
        var account = "acc_" + a;
        var workspace = "ws_" + w;
        if (!Ids.IsValid(account, Ids.Account) || !Ids.IsValid(workspace, Ids.Workspace)) throw Invalid();
        var subject = await Database.Accounts.AsNoTracking().Where(u => u.Id == account && u.DeletedAt == null)
            .Select(u => u.Sub).SingleOrDefaultAsync(ct) ?? throw Invalid();
        var role = change.Values?.GetValueOrDefault("ceiling");
        return await Access.SetMemberAsync(actor, review.Grant.Subject, new(change.RequestId, instance, workspace,
            subject, action, change.Reason, string.IsNullOrEmpty(role) ? null : role), ct, review);
    }
}

public sealed class EntitlementResource(IAccountsDbContext db, OperatorAccess access, ProductCatalog catalog, TimeProvider clock)
    : AccessResource(db, access, Definition)
{
    public static AdminResource Definition { get; } = new("entitlements", "Workspace entitlements",
        "Search by exact workspace ID. Grants never add members. A paid override requires a separate permission and expiry.",
        [new("instance", "Instance"), new("state", "Access"), new("profile", "Profile"), new("expiresAt", "Expiry"),
            new("actor", "Decided by"), new("reason", "Reason"), new("workspace", "Workspace"), new("profiles", "Available profiles")],
        [
            new("grant", "Grant", "Set a manual grant. Active paid access retains precedence.",
                Fields: [new("profile", "Profile", "text", true, 40), new("expiresAt", "Expiry", "datetime", false, 35)]),
            new("override", "Override paid access", "Replace the effective profile until the required expiry. Subscription billing continues.",
                Fields: [new("profile", "Profile", "text", true, 40), new("expiresAt", "Expiry", "datetime", true, 35)]),
            new("revoke", "Revoke", "Remove the manual grant. Paid and free access may still apply.", Kind: "remove"),
            new("suspend", "Suspend", "Hold access even on a paid plan. Subscription billing continues.", Kind: "remove"),
            new("resume", "Resume", "Remove the hold and re-evaluate normal access.")
        ], AdminGroups.People, [new("access", "Access"), new("history", "History")]);

    protected override async Task<AdminPage> RowsAsync(AdministrationGrant grant, string query, string? view, int offset,
        CancellationToken ct)
    {
        if (!Ids.IsValid(query, Ids.Workspace) || !await Database.Workspaces.AsNoTracking()
                .AnyAsync(w => w.Id == query && w.DeletedAt == null, ct)) return new([], null);
        var self = await (from m in Database.Members.AsNoTracking()
                          join a in Database.Accounts on m.AccountId equals a.Id
                          where m.WorkspaceId == query && a.Sub == grant.Subject select m).AnyAsync(ct);
        var instances = grant.GrantInstances.Order(StringComparer.Ordinal).ToArray();
        var shown = view == "history" ? [] : instances;
        var scopes = instances.Concat(instances.Select(instance => OperatorAccess.Suspension + instance)).ToArray();
        var decisions = Database.OperatorDecisions.AsNoTracking()
            .Where(d => d.Target == query && scopes.Contains(d.Scope));
        var now = clock.GetUtcNow().UtcDateTime;
        var rows = new List<AdminItem>();
        if (offset < shown.Length)
        {
            var billing = await Database.WorkspaceBillings.AsNoTracking()
                .SingleOrDefaultAsync(b => b.WorkspaceId == query, ct);
            var current = await decisions.Where(d => d.ReplacedAt == null).ToDictionaryAsync(d => d.Scope, ct);
            foreach (var id in shown.Skip(offset).Take(PageSize + 1))
            {
                var product = catalog.Products[id];
                var decision = current.GetValueOrDefault(id);
                var hold = current.GetValueOrDefault(OperatorAccess.Suspension + id);
                var active = decision is { Action: "grant" } && !(decision.ExpiresAt <= now);
                var suspended = hold?.Action == "suspend";
                var state = !active ? "Default" : decision!.Override ? "Override" : "Granted";
                if (suspended) state += " · suspended";
                var actions = new List<string>();
                if (!self)
                {
                    if (!active || !decision!.Override || grant.Allows("entitlements.override"))
                    {
                        actions.Add("grant");
                        if (active) actions.Add("revoke");
                    }
                    actions.Add("override");
                    actions.Add(suspended ? "resume" : "suspend");
                }
                var profiles = string.Join(", ", product.Tiers.Keys);
                var summary = suspended ? hold : decision;
                rows.Add(new($"{query}_{id}", AccessReview.Entitlement(catalog, id, query, decision, hold, billing?.Version ?? 0, now),
                    new()
                    {
                        ["instance"] = id, ["workspace"] = query,
                        ["profiles"] = profiles.Length <= 2000 ? profiles : profiles[..1999] + "…",
                        ["state"] = state, ["profile"] = active ? decision!.Profile! : "",
                        ["expiresAt"] = active ? Utc(decision!.ExpiresAt) : "",
                        ["actor"] = summary?.Actor ?? "", ["reason"] = summary?.Reason ?? ""
                    }, Allowed(grant, actions.ToArray())));
            }
        }
        if (view != "access" && rows.Count <= PageSize)
        {
            var history = await decisions.OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Revision).ThenBy(d => d.Id)
                .Skip(Math.Max(0, offset - shown.Length)).Take(PageSize + 1 - rows.Count).ToListAsync(ct);
            rows.AddRange(history.Select(d => new AdminItem(d.Id.ToString("N"), d.Id.ToString("N"),
                new()
                {
                    ["instance"] = OperatorAccess.SuspendedProduct(d.Scope), ["workspace"] = query,
                    ["profiles"] = "History", ["state"] = $"{d.CreatedAt:O} · {(d.Override ? "override" : d.Action)}",
                    ["profile"] = d.Profile ?? "", ["expiresAt"] = Utc(d.ExpiresAt), ["actor"] = d.Actor, ["reason"] = d.Reason
                }, [])));
        }
        return Page(rows, offset);

        static string Utc(DateTime? value) => value is { } date
            ? DateTime.SpecifyKind(date, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture) : "";
    }

    protected override Task<OperatorDecision> ApplyAsync(string actor, AccessReview review, string action, AdminChange change,
        CancellationToken ct)
    {
        if (change.ItemId.Split('_', 3) is not ["ws", var id, var product] ||
            !review.Grant.GrantInstances.Contains(product)) throw AccessReview.Denied();
        var expiry = change.Values?.GetValueOrDefault("expiresAt");
        return Access.GrantAsync(actor, new(change.RequestId, "ws_" + id, product,
            action == "override" ? "grant" : action, change.Reason, change.Values?.GetValueOrDefault("profile"),
            string.IsNullOrEmpty(expiry) ? null : DateTimeOffset.Parse(expiry, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
            action == "override"), ct, review);
    }
}
