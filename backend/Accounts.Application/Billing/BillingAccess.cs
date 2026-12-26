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
    /// <summary>The Billing page. <paramref name="result"/> says what happened at Stripe, such as <c>checkout=success</c>.</summary>
    public static string BillingPage(AppOptions app, string workspaceId, string? result = null) =>
        app.BuildUrl($"/w/{Uri.EscapeDataString(workspaceId)}/billing{(result == null ? "" : "?" + result)}");
}
