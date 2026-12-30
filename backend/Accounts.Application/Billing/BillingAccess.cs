using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Workspaces;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Billing;

/// <summary>
/// Who may do what with billing (saas-design.md 12.4, decided for CP2): Owners do everything; Admins add seats, buy credit
/// and set the on-demand spend limit; Members and Viewers only read.
/// </summary>
public static class BillingRules
{
    public static bool CanManage(WorkspaceRole role) => role == WorkspaceRole.Owner;

    public static bool CanSpend(WorkspaceRole role) => role is WorkspaceRole.Owner or WorkspaceRole.Admin;

    /// <summary>
    /// Refuses whoever may not manage billing now. A change can wait for the billing lock while another one talks to Stripe,
    /// so its handler asks again with the lock: they may have lost their role meanwhile, and the team may be gone.
    /// </summary>
    /// <returns>The workspace as it is now.</returns>
    public static async Task<Workspace> RequireManageAsync(
        this IAccountsDbContext db, string workspaceRef, string accountId, string action, CancellationToken cancellationToken)
    {
        var workspace = await db.GetForMemberAsync(workspaceRef, accountId, cancellationToken);
        return CanManage(workspace.RequireMember(accountId).Role) ? workspace : throw OwnerOnly(action);
    }

    /// <summary>The same for what Admins may do too (<see cref="RequireManageAsync"/>).</summary>
    public static async Task<Workspace> RequireSpendAsync(
        this IAccountsDbContext db, string workspaceRef, string accountId, string action, CancellationToken cancellationToken)
    {
        var workspace = await db.GetForMemberAsync(workspaceRef, accountId, cancellationToken);
        return CanSpend(workspace.RequireMember(accountId).Role) ? workspace : throw OwnerOrAdmin(action);
    }

    public static DomainException OwnerOnly(string action) =>
        DomainException.Forbidden("owner-only", $"Only an Owner can {action}.");

    public static DomainException OwnerOrAdmin(string action) =>
        DomainException.Forbidden("insufficient-role", $"Only Owners and Admins can {action}.");

    public static DomainException Disabled() =>
        DomainException.Conflict("billing-disabled", "Billing isn't set up on this server, so there are no plans to choose.");

    public static void EnsureEnabled(BillingOptions options)
    {
        if (!options.Enabled)
            throw Disabled();
    }

    public static DomainException NoSubscription() =>
        DomainException.Conflict("no-subscription", "This workspace has no subscription. Choose a plan first.");

    /// <summary>The plan ended (<see cref="Accounts.Domain.Billing.WorkspaceBilling.EndedOn"/>): Stripe can't resume or change it.</summary>
    public static DomainException SubscriptionEnded() =>
        DomainException.Conflict("subscription-ended",
            "The subscription has ended and this workspace is on Free. Choose a plan to subscribe again.");

    public static DomainException PlanRequired(string what) =>
        DomainException.Conflict("plan-required", $"{what} needs a paid plan (Pro or Team). Choose a plan first.");
}

/// <summary>Account-center URLs for Stripe's redirects (Checkout success and cancel, the portal's return).</summary>
public static class BillingLinks
{
    /// <summary>The Billing page. <paramref name="result"/> says what happened at Stripe, such as <c>credit=success</c>.</summary>
    public static string BillingPage(AppOptions app, string workspaceId, string? result = null) =>
        Page(app, workspaceId, "billing", result);

    /// <summary>The Plans page, where a checkout for a plan ends.</summary>
    public static string PlansPage(AppOptions app, string workspaceId, string? result = null) =>
        Page(app, workspaceId, "plans", result);

    private static string Page(AppOptions app, string workspaceId, string page, string? result) =>
        app.BuildUrl($"/w/{Uri.EscapeDataString(workspaceId)}/{page}{(result == null ? "" : "?" + result)}");
}
