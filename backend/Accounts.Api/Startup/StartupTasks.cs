using Accounts.Application.Billing;
using Accounts.Application.ClaimSync;
using Accounts.Application.Commerce;
using Accounts.Application.Common;
using Accounts.Application.Usage;
using Accounts.Infrastructure.Email;
using Accounts.Infrastructure.Stripe;
using Microsoft.Extensions.Options;

namespace Accounts.Api.Startup;

/// <summary>What the server writes to its log before it starts serving.</summary>
public static class StartupTasks
{
    /// <summary>Logs how optional parts are configured, and warns about settings unfit for production.</summary>
    public static void LogConfiguration(this WebApplication app)
    {
        var appOptions = app.Services.GetRequiredService<IOptions<AppOptions>>().Value;
        var email = app.Services.GetRequiredService<IOptions<EmailOptions>>().Value;
        var worker = app.Services.GetRequiredService<IOptions<WorkerOptions>>().Value;
        var events = app.Services.GetRequiredService<IOptions<IdentityEventOptions>>().Value;
        var billing = app.Services.GetRequiredService<IOptions<BillingOptions>>().Value;
        var stripe = app.Services.GetRequiredService<IOptions<StripeOptions>>().Value;

        app.Logger.LogInformation(
            "Environment {Environment}; Keycloak events {Events}; email {Email}; background workers {Workers}",
            appOptions.Environment, events.Enabled ? "on" : "off", email.Provider, worker.Enabled ? "on" : "off");

        app.Logger.LogInformation("Billing {Billing}{Mock}", billing.Provider,
            billing.Enabled && stripe.IsMock ? $" (stripe-mock at {stripe.ApiBase})" : "");
        if (billing.Enabled && stripe.ApiKey.StartsWith("sk_live_", StringComparison.Ordinal))
            app.Logger.LogWarning("Stripe:ApiKey is a secret key with full access; use a restricted key (rk_live_...) instead");
        var market = app.Services.GetRequiredService<IOptions<MarketplaceOptions>>().Value;
        if (market is { Enabled: true, Live: false } && stripe.ApiKey.StartsWith("sk_", StringComparison.Ordinal))
            app.Logger.LogWarning("The marketplace runs in test mode with a full Stripe:ApiKey. Try it with a restricted key (rk_test_...) before " +
                "going live: only that shows whether a permission is missing");
        if (market is { Enabled: true, Live: true, CreatorMarketplace: true, AcceptOrders: true } && !stripe.AutomaticTax)
            app.Logger.LogWarning("Creators' titles are sold without sales tax: Stripe:AutomaticTax is off");
        if (market is { Enabled: true, Live: true, ReleaseTransfers: true, ReserveShares: false })
            app.Logger.LogWarning("Marketplace:ReserveShares is off: keep creators' shares in the Stripe balance yourself, or their transfers are refused");
        if (email.Provider == EmailProvider.Log && appOptions.Environment != AppEnvironment.Development)
            app.Logger.LogWarning("Email:Provider is 'log': invitation emails are not sent, and their links are written to the log");
        if (appOptions.IsDevelopment)
            app.Logger.LogWarning("App:Environment is Development: development-only endpoints (credit grants) are enabled");
    }
}
