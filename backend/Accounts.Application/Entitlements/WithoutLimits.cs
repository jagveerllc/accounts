using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Domain.Common;
using Accounts.Domain.Entitlements;
using Accounts.Domain.Workspaces;
using Jagveer.Platform.Contracts.Accounts;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Entitlements;

/// <summary>
/// The workspaces that no plan limits: those that a person of <c>Operator:Unlimited</c> created and still owns, their
/// Personal one included. Whoever runs an installation isn't held to the plans that they sell. Every product gives them what
/// the catalog's Enterprise tier gives, and the included usage has no end.
/// </summary>
/// <remarks>
/// Being made an Owner later doesn't count. Otherwise a Team could end its own limits by making an operator its Owner.
/// </remarks>
public static class WithoutLimits
{
    /// <summary>Which of these workspaces have no limits.</summary>
    public static async Task<IReadOnlySet<string>> WithoutLimitsAsync(
        this IAccountsDbContext db, IReadOnlyCollection<string> workspaceIds, CancellationToken ct)
    {
        var people = db.UnlimitedSubjects;
        if (people.Count == 0 || workspaceIds.Count == 0) return new HashSet<string>();
        return await (from m in db.Members.AsNoTracking()
                      join w in db.Workspaces on m.WorkspaceId equals w.Id
                      join a in db.Accounts on m.AccountId equals a.Id
                      where workspaceIds.Contains(w.Id) && people.Contains(a.Sub) &&
                          m.Role == WorkspaceRole.Owner && m.JoinedAt == w.CreatedAt
                      select w.Id).ToHashSetAsync(StringComparer.Ordinal, ct);
    }

    public static async Task<bool> IsUnlimitedAsync(this IAccountsDbContext db, string accountId, CancellationToken ct)
    {
        var people = db.UnlimitedSubjects;
        return people.Count > 0 && await db.Accounts.AnyAsync(a => a.Id == accountId && people.Contains(a.Sub), ct);
    }

    /// <summary>
    /// The decision that counts for a product of such a workspace: a standing grant of Enterprise, before any plan. What an
    /// operator suspended or overrode for the workspace still comes first, so that they can try a smaller plan there.
    /// </summary>
    public static OperatorDecision? Decision(
        ProductCatalog catalog, string product, string workspaceId, OperatorDecision? made, DateTime now) =>
        made is { Action: "suspend" } || made is { Action: "grant", Override: true } && !(made.ExpiresAt <= now) ||
        catalog.FindProduct(product)?.Tiers.ContainsKey(Tiers.Enterprise) != true
            ? made
            : new OperatorDecision
            {
                Target = workspaceId, Scope = product, Action = "grant", Profile = Tiers.Enterprise, Override = true,
                Actor = Configuration, Reason = "Operator:Unlimited"
            };

    private const string Configuration = "configuration";

    /// <summary>
    /// The limits of a grant. <see cref="Decision"/>'s also says that usage has no end, so that the apps don't hold what they
    /// count themselves, such as AI requests in a day, against the workspace.
    /// </summary>
    public static IReadOnlyDictionary<string, int?> Limits(OperatorDecision grant, IReadOnlyDictionary<string, int?> limits) =>
        grant.Actor == Configuration ? new Dictionary<string, int?>(limits, StringComparer.Ordinal) { [ProductClaim.Usage] = null } : limits;

    /// <summary>
    /// The members limit and the usage of such a workspace. A plan's seats stay: they are bought, one for each person.
    /// </summary>
    public static WorkspaceEntitlements Lift(WorkspaceEntitlements computed, WorkspaceKind kind) => computed with
    {
        UsageTier = Tiers.Enterprise,
        Caps = computed.Caps with { MaxMembers = kind == WorkspaceKind.Personal ? 1 : null },
        IncludedUsageMicros = Money.MaxChargeMicros,
        PaidIncludedMicros = null,
        PeriodUnpaid = false
    };
}
