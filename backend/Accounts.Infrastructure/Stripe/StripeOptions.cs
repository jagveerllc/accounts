using Accounts.Application.Billing;
using Accounts.Application.Commerce;
using Accounts.Application.Common;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Stripe;

/// <summary>
/// Every Stripe API version this service uses, all monthly versions of the same release (additive changes only):
/// <list type="bullet">
/// <item><see cref="Version"/>: our webhook endpoints, and so the events (one of another version is logged with a
/// warning). Move it together with a new webhook endpoint (docs/billing.md).</item>
/// <item><see cref="MarketplaceVersion"/>: the marketplace's own client (<see cref="MarketplaceStripe"/>), the version its
/// payout routes were reviewed with.</item>
/// <item>Billing (<see cref="StripeBillingGateway"/>) calls the API as Stripe.net's own version: 53.3.0 is
/// <c>2026-12-16.endive</c>.</item>
/// </list>
/// </summary>
public static class StripeApi
{
    public const string Version = "2026-10-28.endive";
    public const string MarketplaceVersion = "2026-11-18.endive";
}

/// <summary>The <c>Stripe</c> configuration section, used by <c>Billing:Provider=stripe</c>.</summary>
public sealed class StripeOptions
{
    public const string SectionName = "Stripe";

    /// <summary>A restricted key (<c>rk_</c>) with the permissions in docs/billing.md. Secret.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>The webhook endpoint's signing secret (<c>whsec_</c>). Secret.</summary>
    public string WebhookSecret { get; set; } = string.Empty;

    /// <summary>Stripe Tax on Checkout, subscriptions and invoice previews. Default off.</summary>
    public bool AutomaticTax { get; set; }

    /// <summary>The customer portal configuration (<c>bpc_</c>); empty uses the account's default configuration.</summary>
    public string? PortalConfigurationId { get; set; }

    /// <summary>How often prices and the meter are re-read. Default 10 minutes.</summary>
    public TimeSpan PriceRefreshInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Another API base, for <c>stripe/stripe-mock</c> in development and tests only (refused outside
    /// <c>App:Environment=Development</c>). stripe-mock ignores lookup-key filters, so each lookup key then resolves to
    /// the mock's sample price.
    /// </summary>
    public string? ApiBase { get; set; }

    public bool IsMock => !string.IsNullOrWhiteSpace(ApiBase);
}

/// <summary>
/// The marketplace calls Stripe itself, with billing's key in the mode it is configured for. For real payments that is a restricted key.
/// In test mode, where no money moves, a full one works too.
/// </summary>
public sealed class MarketplaceKeyValidator(IOptions<StripeOptions> stripe) : IValidateOptions<MarketplaceOptions>
{
    public ValidateOptionsResult Validate(string? name, MarketplaceOptions options)
    {
        if (!options.Enabled) return ValidateOptionsResult.Success;
        var prefix = options.Live ? "rk_live_" : "rk_test_";
        if (stripe.Value.IsMock)
            return ValidateOptionsResult.Fail("Marketplace:Enabled doesn't work with Stripe:ApiBase (stripe-mock).");
        return stripe.Value.ApiKey.StartsWith(prefix, StringComparison.Ordinal) ||
                !options.Live && stripe.Value.ApiKey.StartsWith("sk_test_", StringComparison.Ordinal)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"Marketplace:Enabled needs a restricted Stripe:ApiKey ({prefix}...), as Marketplace:Live says.");
    }
}

public sealed class StripeOptionsValidator : IValidateOptions<StripeOptions>
{
    private readonly IOptions<BillingOptions> _billing;
    private readonly IOptions<AppOptions> _app;

    public StripeOptionsValidator(IOptions<BillingOptions> billing, IOptions<AppOptions> app)
    {
        _billing = billing;
        _app = app;
    }

    public ValidateOptionsResult Validate(string? name, StripeOptions options)
    {
        if (!_billing.Value.Enabled)
            return ValidateOptionsResult.Success;

        var failures = new List<string>();
        if (!options.ApiKey.StartsWith("rk_", StringComparison.Ordinal) && !options.ApiKey.StartsWith("sk_", StringComparison.Ordinal))
            failures.Add("Stripe:ApiKey is required with Billing:Provider=stripe (a restricted key, rk_...).");
        if (!options.WebhookSecret.StartsWith("whsec_", StringComparison.Ordinal))
            failures.Add("Stripe:WebhookSecret is required with Billing:Provider=stripe (the webhook endpoint's signing secret, whsec_...).");
        if (options.PriceRefreshInterval < TimeSpan.FromMinutes(1))
            failures.Add("Stripe:PriceRefreshInterval must be at least a minute.");
        if (options.IsMock)
        {
            if (!Uri.TryCreate(options.ApiBase, UriKind.Absolute, out _))
                failures.Add("Stripe:ApiBase must be an absolute URL.");
            if (!_app.Value.IsDevelopment)
                failures.Add("Stripe:ApiBase (stripe-mock) is only allowed with App:Environment=Development.");
        }
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
