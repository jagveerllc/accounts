using Accounts.Application.Abstractions;
using Accounts.Application.Accounts;
using Accounts.Application.Administration;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Application.Common;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Entitlements;
using Accounts.Domain.Workspaces;
using Jagveer.Platform.Contracts;
using Jagveer.Platform.Runtime.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Entitlements;

public sealed record AdmissionDecision(Guid RequestId, string Subject, string Action, string Reason);
public sealed record ProductDecision(Guid RequestId, string WorkspaceId, string Product, string Action,
    string Reason, string? Profile = null, DateTimeOffset? ExpiresAt = null, bool Override = false);

/// <summary>
/// Authenticated operators can approve a subject or change one workspace/product grant. Each operation
/// has an immutable request ID. Billing, grants and loss notifications serialize on the same workspace.
/// </summary>
public sealed class OperatorAccess(IAccountsDbContext db, ProductCatalog catalog,
    IOptions<AdmissionOptions> options, IOptions<BillingOptions> billingOptions, TimeProvider clock)
{
    public const string Suspension = "suspension:";
    internal static string SuspendedProduct(string scope) =>
        scope.StartsWith(Suspension, StringComparison.Ordinal) ? scope[Suspension.Length..] : scope;

    private static readonly ListOrder<OperatorDecision> LongestWaiting = ListOrder<OperatorDecision>.By(d => d.CreatedAt).ThenBy(d => d.Id);
    private static readonly ListOrder<Applicant> FirstApplicant =
        ListOrder<Applicant>.By(a => a.Request.CreatedAt).ThenBy(a => a.Request.Id);

    private sealed class Applicant
    {
        public required OperatorDecision Request { get; init; }
        public required string Subject { get; init; }
        public required WorkspaceKind Kind { get; init; }
    }

    private AdmissionOptions Policy => options.Value;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public bool IsOperator(string sub) => Policy.IsOperator(sub);

    public void RequireOperator(string sub)
    {
        if (!Policy.IsOperator(sub))
            throw DomainException.Forbidden("operator-required", "An installation operator is required.");
    }

    public Task<ListPage<OperatorDecision>> PendingAsync(string? cursor, int? limit, CancellationToken ct) =>
        LongestWaiting.PageAsync(db.OperatorDecisions.AsNoTracking().Where(d => d.Scope == AdmissionOptions.Scope && d.ReplacedAt == null &&
            d.Action == "pending" && !db.Accounts.Any(a => a.Sub == d.Target)), cursor, limit, ct);

    public Task<List<OperatorDecision>> HistoryAsync(string workspaceId, CancellationToken ct) =>
        db.OperatorDecisions.AsNoTracking().Where(d => d.Target == workspaceId && d.Scope != AdmissionOptions.Scope)
            .OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Revision).Take(100).ToListAsync(ct);

    public async Task<OperatorDecision> AdmitAsync(string actor, AdmissionDecision request, CancellationToken ct,
        AccessReview? review = null)
    {
        if (request.Action is not ("allow" or "deny") || !Text(request.Subject, 255))
            throw Invalid();
        var command = new OperatorDecision
        {
            Id = request.RequestId, Scope = AdmissionOptions.Scope, Target = request.Subject, Actor = actor,
            ReviewFingerprint = review?.Fingerprint,
            Action = request.Action, Reason = request.Reason, CreatedAt = Now
        };
        if (await ReplayAsync(command, ct) is { } replay) return replay;
        if (await db.Accounts.AsNoTracking().AnyAsync(a => a.Sub == command.Target, ct))
            throw DomainException.Conflict("already-registered", "Admission controls only apply to new accounts.");
        var prior = await CurrentAsync(command, ct);
        if (review != null)
        {
            if (request.Subject == review.Grant.Subject || Policy.Admission is not ("invite" or "approval"))
                throw AccessReview.Denied();
            review.Check(AccessReview.Admission(Policy.Admission, prior?.Id));
        }
        var decision = Append(command, prior);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || Persistence.IsUniqueViolation(ex))
        {
            db.ClearChanges();
            return await ReplayAsync(command, ct) ?? throw Conflict();
        }
        return decision;
    }

    private async Task<WorkspaceMember> MembershipAsync(string accountId, string workspaceId, CancellationToken ct)
    {
        if (!Ids.IsValid(workspaceId, Ids.Workspace)) throw Workspace.NotFound();
        return await (from m in db.Members.AsNoTracking()
                      join w in db.Workspaces on m.WorkspaceId equals w.Id
                      where w.Id == workspaceId && w.DeletedAt == null && m.AccountId == accountId
                      select m).SingleOrDefaultAsync(ct) ?? throw Workspace.NotFound();
    }

    public async Task<List<InstanceAccess>> AccessAsync(string accountId, string sub, string workspaceId, CancellationToken ct)
    {
        var member = await MembershipAsync(accountId, workspaceId, ct);
        var policy = await InstanceMembership.LoadAsync(db, accountId, [workspaceId], ct);
        var result = new List<InstanceAccess>();
        foreach (var instance in catalog.Products.Values.Where(p => p.CommerceState != "retired"))
        {
            var manages = !Policy.ManagedAccess && (Policy.IsOperator(sub) || instance.Operators.Contains(sub));
            var role = policy.Role(instance, workspaceId, member.Role, member.JoinedAt);
            var state = role != null ? "admitted" : policy.RequestState(instance.Key, workspaceId, member.JoinedAt);
            if (role == null && state != "pending" && !instance.Listed && !manages) continue;
            // A private applicant knows the ID they entered, but no other metadata.
            var name = manages || role != null || instance.Listed ? instance.Name : instance.Key;
            result.Add(new InstanceAccess(instance.Key, name,
                state ?? (instance.Admission == "approval" ? "available" : "restricted"),
                role?.ToString().ToLowerInvariant(), manages));
        }
        return result;
    }

    public async Task RequestInstanceAsync(string accountId, string sub, RequestAdmission request, CancellationToken ct)
    {
        if (catalog.FindProduct(request.InstanceId) is not { Admission: "approval", CommerceState: not "retired" } instance)
            throw Workspace.NotFound();
        var member = await MembershipAsync(accountId, request.WorkspaceId, ct);
        var command = new OperatorDecision
        {
            Id = request.RequestId, Target = request.WorkspaceId, Actor = accountId,
            Scope = InstanceMembership.Scope(instance.Key, accountId), Action = "pending",
            Reason = "Requested instance admission", CreatedAt = Now
        };
        if (await ReplayAsync(command, ct) != null) return;
        var prior = await CurrentAsync(command, ct);
        if (prior?.Action == "deny")
            throw DomainException.Forbidden("admission-denied", "An operator declined this request.");
        if (instance.Admits(sub) || prior?.Action is "allow" or "pending" && prior.CreatedAt >= member.JoinedAt) return;
        Append(command, prior);
        await SaveAsync(ct);
    }

    public Task<ListPage<PendingAdmission>> PendingInstanceAsync(
        string actorSub, string id, string? cursor, int? limit, CancellationToken ct)
    {
        if (catalog.FindProduct(id) is not { } instance ||
            !Policy.IsOperator(actorSub) && !instance.Operators.Contains(actorSub))
            throw DomainException.Forbidden("operator-required", "An operator of this instance is required.");
        var prefix = InstanceMembership.Scope(instance.Key, "");
        var applicants = from d in db.OperatorDecisions.AsNoTracking()
                         join a in db.Accounts on d.Actor equals a.Id
                         join m in db.Members on new { AccountId = d.Actor, WorkspaceId = d.Target }
                             equals new { m.AccountId, m.WorkspaceId }
                         join w in db.Workspaces on m.WorkspaceId equals w.Id
                         where d.Action == "pending" && d.Scope == prefix + d.Actor && d.ReplacedAt == null &&
                               a.DeletedAt == null && w.DeletedAt == null && m.JoinedAt <= d.CreatedAt
                         select new Applicant { Request = d, Subject = a.Sub, Kind = w.Kind };
        return FirstApplicant.PageAsync(applicants, a => new PendingAdmission(a.Request.Id, a.Request.Target, a.Subject,
            a.Request.CreatedAt, a.Kind == WorkspaceKind.Personal ? "personal" : "team"), cursor, limit, ct);
    }

    public async Task<OperatorDecision> SetMemberAsync(string actor, string actorSub, InstanceMemberDecision request,
        CancellationToken ct, AccessReview? review = null)
    {
        if (catalog.FindProduct(request.InstanceId) is not { } instance ||
            (review == null ? !Policy.IsOperator(actorSub) && !instance.Operators.Contains(actorSub) :
                !review.Grant.MemberInstances.Contains(instance.Key) || review.Grant.Subject != actorSub ||
                request.Subject == actorSub || instance.CommerceState == "retired"))
            throw DomainException.Forbidden("operator-required", "An operator of this instance is required.");
        if (!Text(request.Subject, 255) || request.Action is not ("allow" or "deny" or "reset") ||
            request.Role is not (null or "admin" or "member" or "viewer") ||
            request.Role != null && request.Action != "allow" ||
            !Ids.IsValid(request.WorkspaceId, Ids.Workspace)) throw Invalid();
        var member = await (from a in db.Accounts.AsNoTracking()
                            join m in db.Members on a.Id equals m.AccountId
                            join w in db.Workspaces on m.WorkspaceId equals w.Id
                            where a.DeletedAt == null && a.Sub == request.Subject &&
                                  w.Id == request.WorkspaceId && w.DeletedAt == null
                            select new { m.WorkspaceId, m.AccountId, m.JoinedAt, w.Kind, Member = m })
            .SingleOrDefaultAsync(ct) ?? throw Workspace.NotFound();
        // Every product's identity contract requires the personal workspace to have exactly one owner.
        if (member.Kind == WorkspaceKind.Personal && request.Role != null)
            throw DomainException.Invalid("personal-role", "Only team members can have a role limit. Allow personal access without a role.");
        var command = new OperatorDecision
        {
            Id = request.RequestId, Target = member.WorkspaceId, Actor = actor,
            Scope = InstanceMembership.Scope(instance.Key, member.AccountId), Action = request.Action,
            Reason = request.Reason, Profile = request.Role, CreatedAt = Now, ReviewFingerprint = review?.Fingerprint
        };
        if (await ReplayAsync(command, ct) is { } replay) return replay;
        var prior = await CurrentAsync(command, ct);
        if (review != null)
        {
            review.Check(AccessReview.Member(catalog, instance.Key, member.Member, prior?.Id));
            if (request.Role != null && Enum.Parse<WorkspaceRole>(request.Role, true) < member.Member.Role)
                throw AccessReview.Denied();
        }
        if (request.PendingRequestId is { } pending &&
            (prior?.Id != pending || prior.Action != "pending" || prior.CreatedAt < member.JoinedAt))
            throw Conflict();
        var updated = Append(command, prior);
        await SaveAsync(ct);
        return updated;
    }

    public async Task<OperatorDecision> GrantAsync(string actor, ProductDecision request, CancellationToken ct,
        AccessReview? review = null)
    {
        if (!Ids.IsValid(request.WorkspaceId, Ids.Workspace) ||
            request.WorkspaceId != request.WorkspaceId.ToLowerInvariant() ||
            !Text(request.Product, 40) || request.Product != request.Product.ToLowerInvariant() ||
            request.Action is not ("grant" or "revoke" or "suspend" or "resume") ||
            (request.Action == "grant" ? !Text(request.Profile, 64) :
                request.Profile is not null || request.ExpiresAt is not null || request.Override) ||
            (request.Override && request.ExpiresAt is null)) throw Invalid();
        var command = new OperatorDecision
        {
            Id = request.RequestId, Target = request.WorkspaceId, Actor = actor,
            Scope = request.Action is "suspend" or "resume" ? Suspension + request.Product : request.Product,
            Action = request.Action, Reason = request.Reason, Profile = request.Profile, Override = request.Override,
            ExpiresAt = request.ExpiresAt?.UtcDateTime, CreatedAt = Now, ReviewFingerprint = review?.Fingerprint
        };
        if (await ReplayAsync(command, ct) is { } replay) return replay;
        if (catalog.FindProduct(request.Product) is not { } product ||
            (command.Profile is not null && !product.Tiers.ContainsKey(command.Profile))) throw Invalid();
        if (!await db.Workspaces.AnyAsync(w => w.Id == request.WorkspaceId && w.DeletedAt == null, ct))
            throw Workspace.NotFound();

        return await db.WithLockedBillingAsync(request.WorkspaceId, async billing =>
        {
            if (await ReplayAsync(command, ct) is { } concurrent) return concurrent;
            if (!await db.Workspaces.AsNoTracking().AnyAsync(w => w.Id == request.WorkspaceId && w.DeletedAt == null, ct))
                throw Workspace.NotFound();
            var now = Now;
            if (command.ExpiresAt <= now) throw Invalid();
            var holdScope = Suspension + request.Product;
            var current = await db.OperatorDecisions.Where(d => d.Target == request.WorkspaceId &&
                (d.Scope == request.Product || d.Scope == holdScope) && d.ReplacedAt == null)
                .ToDictionaryAsync(d => d.Scope, ct);
            var grant = current.GetValueOrDefault(request.Product);
            var held = current.GetValueOrDefault(holdScope)?.Action == "suspend";
            if (review != null)
            {
                if (!review.Grant.GrantInstances.Contains(request.Product) || product.CommerceState == "retired" ||
                    await db.Members.AsNoTracking().AnyAsync(m => m.WorkspaceId == request.WorkspaceId && m.AccountId == actor, ct))
                    throw AccessReview.Denied();
                // A grant or revocation can also replace a paid override. Keep that power independently scoped.
                if ((request.Override || command.Scope == request.Product && grant is { Override: true } && grant.ExpiresAt > now)
                    && !review.Grant.Allows("entitlements.override")) throw AccessReview.Denied();
                review.Check(AccessReview.Entitlement(catalog, request.Product, request.WorkspaceId,
                    grant, current.GetValueOrDefault(holdScope), billing.Version, now));
            }
            if (grant != null) await SettleExpiredAsync(grant, billing, now, ct);
            var updated = Append(command, current.GetValueOrDefault(command.Scope));
            if (catalog.TracksServing(request.Product))
            {
                var unlimited = (await db.WithoutLimitsAsync([request.WorkspaceId], ct)).Count > 0;
                // Where the right to serve comes from, null without one. Falling back to Free loses the plan's or the
                // grant's right, as at a plan's end.
                string? Source(OperatorDecision? value, bool suspended)
                {
                    if (unlimited) value = WithoutLimits.Decision(catalog, request.Product, request.WorkspaceId, value, now);
                    var state = ServingEntitlementService.Decide(catalog, billingOptions.Value.Enabled, request.Product,
                        billing, value, now, onFree: true);
                    if (suspended || !state.CanServe) return null;
                    return state.GrantSource == "manual" && value?.Profile == Tiers.Free ? Tiers.Free : state.GrantSource;
                }
                var nextHeld = command.Scope == holdScope ? updated.Action == "suspend" : held;
                var nextGrant = command.Scope == holdScope ? grant : updated;
                var (before, after) = (Source(grant, held), Source(nextGrant, nextHeld));
                if (before != null && (after == null || after == Tiers.Free && before != Tiers.Free))
                    Lose(updated, now, now);
            }
            await SaveAsync(ct);
            return updated;
        }, ct);
    }

    // Expiry wakes claim sync even without Stripe. Read-side checks apply the deadline immediately.
    // Returns how many targets were due.
    public async Task<int> ExpireAsync(CancellationToken ct)
    {
        var now = Now;
        var targets = await db.OperatorDecisions.AsNoTracking()
            .Where(d => d.ReplacedAt == null && d.SettledAt == null && d.ExpiresAt <= now &&
                db.Workspaces.Any(w => w.Id == d.Target && w.DeletedAt == null))
            .OrderBy(d => d.ExpiresAt).Take(100).Select(d => d.Target).ToArrayAsync(ct);
        foreach (var id in targets.Distinct())
        {
            await db.WithLockedBillingAsync(id, async billing =>
            {
                var due = await db.OperatorDecisions.Where(d => d.Target == id && d.ReplacedAt == null &&
                    d.SettledAt == null && d.ExpiresAt <= now).ToListAsync(ct);
                foreach (var item in due) await SettleExpiredAsync(item, billing, now, ct);
                if (due.Count > 0) await db.SaveChangesAsync(ct);
                return true;
            }, ct);
            db.ClearChanges();
        }
        return targets.Length;
    }

    private async Task SettleExpiredAsync(OperatorDecision item, WorkspaceBilling billing,
        DateTime now, CancellationToken ct)
    {
        if (item.SettledAt != null || item.ExpiresAt is not { } end || end > now) return;
        if (!await db.Workspaces.AnyAsync(w => w.Id == item.Target && w.DeletedAt == null, ct)) return;
        item.SettledAt = now;
        if (!Publishes(item, catalog)) return;
        if ((await db.WithoutLimitsAsync([item.Target], ct)).Count > 0) return;
        if (await db.OperatorDecisions.AsNoTracking().AnyAsync(d => d.Target == item.Target &&
            d.Scope == Suspension + item.Scope && d.Action == "suspend" && d.CreatedAt < end &&
            (d.ReplacedAt == null || d.ReplacedAt >= end), ct)) return;
        // A nonpublishing paid profile can already have displaced a complimentary grant. Expiring
        // that shadowed grant is not a second loss. Do not apply a later subscription retroactively.
        if (billingOptions.Value.Enabled && billing.CurrentPeriodStart <= end)
        {
            if (ServingEntitlementService.Decide(catalog, true, item.Scope, billing, null, end).CanServe)
                return;
            if (billing.CurrentPeriodStart < end &&
                ServingEntitlementService.Decide(catalog, true, item.Scope, billing, item, end.AddTicks(-1))
                    .GrantSource != "manual")
                return;
        }
        Lose(item, end, now);
    }

    private void Lose(OperatorDecision decision, DateTime at, DateTime now) =>
        db.AddServingLoss(ServingLossEvent.Create($"manual:{decision.Id:N}",
            SuspendedProduct(decision.Scope), decision.Target, at, now));

    public static bool Publishes(OperatorDecision d, ProductCatalog catalog) =>
        d.Action == "grant" && d.Profile is { } key &&
        catalog.FindProduct(d.Scope)?.Publishes(key) == true;

    private Task<OperatorDecision?> CurrentAsync(OperatorDecision command, CancellationToken ct) =>
        db.OperatorDecisions.SingleOrDefaultAsync(d => d.Scope == command.Scope &&
            d.Target == command.Target && d.ReplacedAt == null, ct);

    private OperatorDecision Append(OperatorDecision command, OperatorDecision? prior)
    {
        var now = Now;
        if (prior != null) prior.ReplacedAt = now;
        var next = new OperatorDecision
        {
            Id = command.Id, Target = command.Target, Scope = command.Scope, Action = command.Action,
            Actor = command.Actor, Reason = command.Reason, CreatedAt = now, ExpiresAt = command.ExpiresAt,
            Override = command.Override, Profile = command.Profile, Revision = (prior?.Revision ?? 0) + 1,
            ReviewFingerprint = command.ReviewFingerprint
        };
        db.OperatorDecisions.Add(next);
        return next;
    }

    private async Task<OperatorDecision?> ReplayAsync(OperatorDecision command, CancellationToken ct)
    {
        if (command.Id == Guid.Empty || !Text(command.Reason, 512)) throw Invalid();
        var existing = await db.OperatorDecisions.AsNoTracking().SingleOrDefaultAsync(d => d.Id == command.Id, ct);
        if (existing == null) return null;
        if (existing.ReviewFingerprint != command.ReviewFingerprint ||
            existing.Scope != command.Scope || existing.Target != command.Target || existing.Actor != command.Actor ||
            existing.Action != command.Action || existing.Reason != command.Reason || existing.Profile != command.Profile ||
            existing.Override != command.Override || existing.ExpiresAt?.Ticks / 10 != command.ExpiresAt?.Ticks / 10)
            throw DomainException.Conflict("request-reused", "Use a different request ID for a different operation.");
        return existing;
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || Persistence.IsUniqueViolation(ex))
        {
            throw Conflict();
        }
    }

    private static DomainException Conflict() =>
        DomainException.Conflict("operator-conflict", "Refresh the current decision and try again.");

    private static bool Text(string? text, int max) => !string.IsNullOrWhiteSpace(text) &&
        text.Length <= max && text == text.Trim() && !text.Any(char.IsControl);

    private static DomainException Invalid() =>
        DomainException.Invalid("invalid-decision", "Provide a request ID, valid scope, decision and audit reason.");
}
