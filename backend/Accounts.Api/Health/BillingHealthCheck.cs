using Accounts.Application.Billing;
using Accounts.Application.Common;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Accounts.Api.Health;

/// <summary>
/// Readiness with <c>Billing:Provider=stripe</c>: every catalog lookup key (and the on-demand meter) resolved in Stripe.
/// Outside Development a missing key or an unreachable Stripe before the first load is Unhealthy (the reason is
/// logged); in Development it is Degraded, which still answers 200.
/// </summary>
public sealed class BillingHealthCheck : IHealthCheck
{
    private readonly PriceBook _prices;
    private readonly IBillingGateway _gateway;
    private readonly BillingOptions _billing;
    private readonly AppOptions _app;

    public BillingHealthCheck(PriceBook prices, IBillingGateway gateway, IOptions<BillingOptions> billing, IOptions<AppOptions> app)
    {
        _prices = prices;
        _gateway = gateway;
        _billing = billing.Value;
        _app = app.Value;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!_billing.Enabled)
            return HealthCheckResult.Healthy("Billing is off.");
        await _prices.EnsureLoadedAsync(_gateway, cancellationToken);

        string? problem = null;
        if (_prices.LoadedAt is null)
            problem = $"Stripe prices haven't loaded: {_prices.LastError ?? "unknown error"}";
        else if (_prices.Missing.Count > 0)
            problem = $"Stripe has no active price for these catalog lookup keys: {string.Join(", ", _prices.Missing)}. " +
                      "Run scripts/stripe-bootstrap or fix the catalog.";
        if (problem is null)
            return HealthCheckResult.Healthy();
        return _app.IsDevelopment ? HealthCheckResult.Degraded(problem) : HealthCheckResult.Unhealthy(problem);
    }
}
