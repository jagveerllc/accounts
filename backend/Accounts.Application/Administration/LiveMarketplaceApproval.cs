using System.Text.RegularExpressions;
using Accounts.Application.Commerce;
using Accounts.Application.Common;

namespace Accounts.Application.Administration;

/// <summary>
/// Nonsecret change-control reference for one live installation: it lets operators act on real payments, and lets the first
/// start claim the database for that Stripe account. Never activates commerce.
/// </summary>
public sealed class LiveMarketplaceApproval
{
    public string InstallationId { get; set; } = "";
    public string PlatformAccount { get; set; } = "";
    public string ApprovalId { get; set; } = "";
    public string[] Actions { get; set; } = [];

    public bool Valid() =>
        Regex.IsMatch(InstallationId, @"\A[a-z0-9][a-z0-9_-]{0,62}\z") &&
        Regex.IsMatch(PlatformAccount, @"\Aacct_[a-zA-Z0-9]{1,64}\z") &&
        Regex.IsMatch(ApprovalId, @"\A[a-zA-Z0-9][a-zA-Z0-9_-]{2,47}\z") &&
        Actions.Length > 0 && Actions.Distinct().Count() == Actions.Length &&
        Actions.All(a => a is "refund" or "release" or "reconcile" or "resolve" or "loss" or "recover" or "check" or "confirm" or "retry");

    public bool Matches(MarketplaceOptions market) =>
        Valid() && market is { Enabled: true, Live: true } && market.InstallationId == InstallationId &&
        market.PlatformAccount == PlatformAccount;

    public bool Permitted(AdministrationOptions administration, MarketplaceOptions market, AppOptions app)
    {
        if (!administration.Enabled || !administration.ManageMarketplace || !Matches(market) ||
            app.Environment != AppEnvironment.Production || !Uri.TryCreate(app.PublicUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.IsLoopback || uri.UserInfo != "" ||
            administration.ReviewCatalog && (administration.Catalog.Environment != "production" ||
                administration.Catalog.StripeAccount != null && administration.Catalog.StripeAccount != PlatformAccount))
            return false;
        foreach (var action in Actions)
        {
            var staff = administration.Grants.Where(g => g.Allows("marketplace." + action)).ToArray();
            if (!staff.Any(g => g.Allows("marketplace.approve") && (administration.SoleOperator ||
                staff.Any(other => other.Subject != g.Subject && !other.Allows("marketplace.approve"))))) return false;
        }
        return true;
    }
}
