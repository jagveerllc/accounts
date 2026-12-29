using Accounts.Application.Abstractions;
using Accounts.Application.ClaimSync;
using Accounts.Application.Common;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Billing;

/// <summary>
/// Loads the Stripe prices at startup (retrying every 30 seconds until it works) and refreshes them every
/// <c>Stripe:PriceRefreshInterval</c>. Every API process runs it, workers or not.
/// </summary>
public sealed class PriceBookRefreshWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly PriceBook _prices;
    private readonly PriceBookOptions _options;

    public PriceBookRefreshWorker(IServiceScopeFactory scopes, PriceBook prices, IOptions<PriceBookOptions> options)
    {
        _scopes = scopes;
        _prices = prices;
        _options = options.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            bool loaded;
            await using (var scope = _scopes.CreateAsyncScope())
                loaded = await _prices.RefreshAsync(scope.ServiceProvider.GetRequiredService<IBillingGateway>(), stoppingToken);
            try
            {
                await Task.Delay(loaded ? _options.PriceRefreshInterval : TimeSpan.FromSeconds(30), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}

/// <summary>How often prices are re-read from Stripe (bound from the <c>Stripe</c> section).</summary>
public sealed class PriceBookOptions
{
    public TimeSpan PriceRefreshInterval { get; set; } = TimeSpan.FromMinutes(10);
}

/// <summary>
/// The billing worker: pending changes at renewal, unwanted subscriptions, deleted workspaces' subscriptions,
/// Stripe customers' billing names and emails, time-based entitlement changes, on-demand meter events and their reconciliation,
/// deleted workspaces' Stripe customers once nothing is owed or due, and pruning old webhook event IDs.
/// One replica at a time (lease <c>billing</c>).
/// </summary>
public sealed class BillingWorker : LeasedWorker
{
    private readonly BillingOptions _options;
    private readonly ReconcileAbandonedCheckoutsCommand _abandoned = new();

    public BillingWorker(IServiceScopeFactory scopes, IOptions<BillingOptions> options, ILogger<BillingWorker> logger)
        : base(scopes, logger)
    {
        _options = options.Value;
    }

    protected override string LeaseName => "billing";

    protected override TimeSpan Interval => _options.WorkerInterval;

    protected override async Task<bool> RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        // During a rolling deploy only the process holding the current catalog may change renewals.
        if (await services.GetRequiredService<CatalogFingerprint>().IsStaleAsync(
                services.GetRequiredService<IAccountsDbContext>(), cancellationToken)) return false;
        var mediator = services.GetRequiredService<IMediator>();
        IRequest<int>[] steps =
        [
            new CloseSalesCommand(),
            _abandoned,
            new ApplyPendingChangesCommand(),
            new EnforcePaidSeatsCommand(),
            new ResolveDuplicateSubscriptionsCommand(),
            new SettleDeletedWorkspacesCommand(),
            new SyncBillingCustomersCommand(),
            new RefreshTimedEntitlementsCommand(),
            new ReportOnDemandUsageCommand(),
            new ReconcileOnDemandCommand(),
            new DeleteCustomersOfDeletedWorkspacesCommand(),
            new PruneProcessedEventsCommand()
        ];
        foreach (var step in steps)
        {
            var name = $"run the billing step {step.GetType().Name}";
            try
            {
                await mediator.Send(step, cancellationToken);
                Tries.Worked(name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                services.GetService<OperationalMetrics>()?.BillingStepFailure(step.GetType().Name);
                Tries.Failed(name, ex);
            }
        }
        return false;
    }
}
