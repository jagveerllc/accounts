using Accounts.Application.Abstractions;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Entitlements;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Entitlements;

/// <summary>
/// The entitlement API's answers (<c>/v1/entitlements</c>, which Ayrport asks on every check): product-scoped
/// publishing and serving state from the database at this moment. Nothing here may be cached past the request: early
/// revocation, role removal and workspace deletion show at the next call.
/// </summary>
public sealed class ServingEntitlementService(
    IAccountsDbContext db, ProductCatalog catalog, IOptions<BillingOptions> billingOptions, TimeProvider clock)
{
    /// <summary>The feature that lets a workspace publish and serve a product's content (Ayrport's games).</summary>
    public const string PublishFeature = "publish_games";

    private readonly bool _billingEnabled = billingOptions.Value.Enabled;

    /// <summary>
    /// The person's role in the workspace, or 404 <c>workspace-not-found</c> when they aren't a member, the workspace
    /// doesn't exist or was deleted. The ID is answered as asked.
    /// </summary>
    public async Task<MembershipDto> ResolveAsync(
        string product, string workspaceId, string accountSub, CancellationToken cancellationToken)
    {
        var id = Normalize(workspaceId) ?? throw Workspace.NotFound();
        var accountId = await AccountIdAsync(accountSub, cancellationToken) ?? throw Workspace.NotFound();
        var workspace = await db.Workspaces.AsNoTracking().Include(w => w.Members)
            .SingleOrDefaultAsync(w => w.Id == id && w.DeletedAt == null, cancellationToken);
        var member = workspace?.FindMember(accountId) ?? throw Workspace.NotFound();
        var membership = await InstanceMembership.LoadAsync(db, accountId, [id], cancellationToken);
        var instance = catalog.FindProduct(product) ?? throw Workspace.NotFound();
        var role = membership.Role(instance, id, member.Role, member.JoinedAt) ?? throw Workspace.NotFound();
        return new MembershipDto(workspaceId, role);
    }

    /// <summary>The person's workspaces (deleted Teams left out), Personal first, then by name; none without an account.</summary>
    public async Task<IReadOnlyList<MemberWorkspaceDto>> WorkspacesAsync(
        string product, string accountSub, CancellationToken cancellationToken)
    {
        if (await AccountIdAsync(accountSub, cancellationToken) is not { } accountId)
            return [];

        var workspaces = await db.Workspaces.AsNoTracking().Include(w => w.Members)
            .Where(w => w.DeletedAt == null && w.Members.Any(m => m.AccountId == accountId))
            .ToListAsync(cancellationToken);
        var ids = workspaces.Select(w => w.Id).ToArray();
        var policy = await InstanceMembership.LoadAsync(db, accountId, ids, cancellationToken);
        var instance = catalog.FindProduct(product) ?? throw Workspace.NotFound();
        WorkspaceRole? Role(Workspace workspace)
        {
            var member = workspace.FindMember(accountId)!;
            return policy.Role(instance, workspace.Id, member.Role, member.JoinedAt);
        }
        var billings = await db.WorkspaceBillings.AsNoTracking()
            .Where(b => ids.Contains(b.WorkspaceId))
            .ToDictionaryAsync(b => b.WorkspaceId, cancellationToken);
        var grants = await DecisionsAsync(product, ids, cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        return workspaces.Where(w => Role(w) != null).OrderBy(w => w.Kind == WorkspaceKind.Personal ? 0 : 1)
            .ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(w => w.Id, StringComparer.Ordinal)
            .Select(w =>
            {
                var role = Role(w)!.Value;
                var state = Evaluate(product, billings.GetValueOrDefault(w.Id), grants.GetValueOrDefault(w.Id), now);
                return new MemberWorkspaceDto(w.Id, w.Slug, w.Name, w.Kind, role,
                    state.CanServe && role.CanUseProducts(), state.PaidThrough);
            })
            .ToArray();
    }

    private async Task<Dictionary<string, OperatorDecision>> DecisionsAsync(
        string product, string[] ids, CancellationToken ct)
    {
        var holdScope = OperatorAccess.Suspension + product;
        var decisions = await db.OperatorDecisions.AsNoTracking().Where(d => d.ReplacedAt == null &&
            (d.Scope == product || d.Scope == holdScope && d.Action == "suspend") &&
            ids.Contains(d.Target)).ToListAsync(ct);
        var current = decisions.GroupBy(d => d.Target).ToDictionary(g => g.Key,
            g => g.OrderByDescending(d => d.Action == "suspend").First());
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var id in await db.WithoutLimitsAsync(ids, ct))
        {
            if (WithoutLimits.Decision(catalog, product, id, current.GetValueOrDefault(id), now) is { } counts)
                current[id] = counts;
        }
        return current;
    }

    /// <summary>One answer per workspace asked about, in that order, with the ID as asked.</summary>
    public async Task<IReadOnlyList<WorkspaceAvailability>> AvailabilityAsync(
        string product, IReadOnlyList<string> workspaceIds, CancellationToken ct)
    {
        var asked = workspaceIds.Distinct(StringComparer.Ordinal).ToArray();
        var ids = asked.Select(Normalize).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var known = await db.Workspaces.AsNoTracking().Where(w => ids.Contains(w.Id))
            .Select(w => new { w.Id, w.DeletedAt, w.ClaimRevision }).ToDictionaryAsync(w => w.Id, ct);
        var grants = await DecisionsAsync(product, ids, ct);
        var billings = await db.WorkspaceBillings.AsNoTracking()
            .Where(b => ids.Contains(b.WorkspaceId)).ToDictionaryAsync(b => b.WorkspaceId, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        return asked.Select(id =>
        {
            if (Normalize(id) is not { } key || !known.TryGetValue(key, out var workspace))
                return WorkspaceAvailability.Absent(id, "unknown");
            if (workspace.DeletedAt != null) return WorkspaceAvailability.Absent(id, "deleted") with { Revision = workspace.ClaimRevision };
            var state = Evaluate(product, billings.GetValueOrDefault(key), grants.GetValueOrDefault(key), now);
            return state with { WorkspaceId = id, Revision = workspace.ClaimRevision };
        }).ToArray();
    }

    private Task<string?> AccountIdAsync(string accountSub, CancellationToken cancellationToken) =>
        db.Accounts.AsNoTracking().Where(a => a.Sub == accountSub && a.DeletedAt == null).Select(a => a.Id).SingleOrDefaultAsync(cancellationToken);

    /// <summary>The stored form of a workspace ID, or null for anything that isn't one.</summary>
    private static string? Normalize(string? workspaceId) =>
        Ids.IsValid(workspaceId, Ids.Workspace) ? workspaceId!.ToLowerInvariant() : null;

    /// <summary>
    /// Serving needs a live plan (not suspended, and no past-due grace) whose tier for the product has
    /// <see cref="PublishFeature"/>, and a period that covers this instant (<see cref="AyrportServingSchedule"/>: a paid
    /// invoice, or a renewal whose invoice is still a draft). It ends at exactly the covered period's end. While serving,
    /// <c>paidThrough</c> is that end; otherwise the end of the latest paid period. Limits are the paid tier's while
    /// serving, Free's otherwise, and an empty map when the product isn't included. Without a plan for the product, a
    /// workspace serves on Free when Free grants <see cref="PublishFeature"/>: with no end and no dates.
    /// </summary>
    private WorkspaceAvailability Evaluate(
        string product, WorkspaceBilling? billing, OperatorDecision? decision, DateTime now) =>
        catalog.FindProduct(product)?.Suspended == true ? WorkspaceAvailability.Absent("", "suspended") :
            Decide(catalog, _billingEnabled, product, billing, decision, now, onFree: true);

    /// <summary>Shared by the live availability API and the durable billing and grant transitions.</summary>
    /// <param name="onFree">
    /// Leave it out to ask about paid and granted rights only: Free's own publishing never counts as the right that
    /// ended or replaced another one.
    /// </param>
    public static WorkspaceAvailability Decide(ProductCatalog catalog, bool billingEnabled, string product,
        WorkspaceBilling? billing, OperatorDecision? decision, DateTime now, bool onFree = false)
    {
        var action = decision?.Action;
        var profile = decision?.Profile;
        var expiresAt = decision?.ExpiresAt;
        var preferManual = decision?.Override == true;
        if (action == "suspend")
            return WorkspaceAvailability.Absent("", "suspended");
        var plan = billingEnabled && billing is not null
            ? PlanCalculator.Compute(billing, catalog, now, TimeSpan.Zero)
            : null;
        EntitlementCalculator.ComputeProducts(catalog, plan).TryGetValue(product, out var entitlement);
        var covered = billing is null ? null : AyrportServingSchedule.CoveredThrough(billing, now);
        // The billing row is shared. Disclose a payment boundary only to the instance whose
        // item was purchased. In particular an unrelated sibling cannot start a retention clock.
        var paidThrough = billing?.PaidThrough;
        if (catalog.HasInstanceBindings && billing != null && paidThrough != null)
        {
            bool Covers(PlanItem item) => catalog.Billing.FindItem(item.Item) is { } price &&
                catalog.ProfilesOf(price).ContainsKey(product);
            if (!billing.Items.Any(Covers))
                paidThrough = billing.RetainedItems?.Any(Covers) == true && billing.RetainedUntil is { } end
                    ? end < paidThrough ? end : paidThrough
                    : null;
        }
        var paidProduct = plan is { Suspended: false } && plan.ProductTiers.ContainsKey(product) && covered > now;
        var canServe = paidProduct && entitlement?.Features.Contains(PublishFeature) == true;
        if (action == "grant" && (expiresAt == null || expiresAt > now) && (!paidProduct || preferManual))
        {
            if (profile == null || catalog.FindProduct(product)?.Tiers.GetValueOrDefault(profile) is not { } manual)
                return WorkspaceAvailability.Absent("", "unknown");
            var publishes = manual.Features.Contains(PublishFeature);
            return new WorkspaceAvailability("", "active", publishes, Utc(paidThrough),
                publishes ? Utc(expiresAt) : null, publishes && expiresAt == null, manual.Limits, null, "manual");
        }

        if (!canServe && plan is not null)
            EntitlementCalculator.ComputeProducts(catalog, null).TryGetValue(product, out entitlement);
        if (!paidProduct && onFree && entitlement?.Features.Contains(PublishFeature) == true)
            return new WorkspaceAvailability("", "active", true, null, null, true, entitlement.Limits, null, Tiers.Free);

        // The earliest the right can end on its own: the covered period's end, or retained items that run out sooner.
        DateTime? validUntil = canServe ? covered : null;
        if (canServe && billing?.RetainedUntil is { } retainedUntil && retainedUntil > now && retainedUntil < validUntil)
            validUntil = retainedUntil;

        // Ayrport can delete releases after a retention period starting at endedAt.
        // A grant may have expired during paid coverage, or continued after billing ended.
        // Never backdate retention to the earlier of these two independent boundaries.
        var endedAt = decision?.Action == "revoke" ? decision.CreatedAt : expiresAt;
        if (paidThrough is { } paid && (endedAt == null || paid > endedAt))
            endedAt = paid;
        return new WorkspaceAvailability("", "active", canServe, Utc(canServe ? covered : paidThrough),
            Utc(validUntil), false, entitlement?.Limits ?? new Dictionary<string, int?>(),
            canServe || endedAt > now ? null : Utc(endedAt), canServe ? "subscription" : "none");
    }

    private static DateTimeOffset? Utc(DateTime? value) =>
        value is { } at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null;
}

/// <param name="Limits">Every limit of the product, as the catalog names them; null is unlimited.</param>
public sealed record WorkspaceAvailability(
    string WorkspaceId, string WorkspaceState, bool CanServe, DateTimeOffset? PaidThrough, DateTimeOffset? ValidUntil,
    bool Permanent, IReadOnlyDictionary<string, int?> Limits, DateTimeOffset? EndedAt, string GrantSource)
{
    public long Revision { get; init; }

    public static WorkspaceAvailability Absent(string id, string state) =>
        new(id, state, false, null, null, false, new Dictionary<string, int?>(), null, "none");
}

/// <summary><c>POST /v1/entitlements/workspaces</c>: one of the person's workspaces.</summary>
public sealed record MemberWorkspaceDto(
    string WorkspaceId, string Slug, string Name, WorkspaceKind Kind, WorkspaceRole Role, bool CanPublish,
    DateTimeOffset? PaidThrough);

/// <summary><c>POST /v1/entitlements/resolve</c>: the person's role in the workspace.</summary>
public sealed record MembershipDto(string WorkspaceId, WorkspaceRole Role);
