using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.ClaimSync;
using Accounts.Infrastructure.Stripe;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Accounts.Infrastructure.Commerce;

/// <summary>Books the marketplace's Stripe events, sends or takes back creators' shares and follows their payouts.</summary>
public sealed class MarketplaceWorker(IServiceScopeFactory scopes, ILogger<MarketplaceWorker> logger)
    : LeasedWorker(scopes, logger)
{
    protected override string LeaseName => "marketplace";
    protected override TimeSpan Interval => TimeSpan.FromSeconds(10);

    protected override async Task<bool> RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        // A worker with an older catalog must not consume a new instance's closure events.
        if (await services.GetRequiredService<CatalogFingerprint>().IsStaleAsync(
                services.GetRequiredService<IAccountsDbContext>(), cancellationToken)) return false;
        var store = services.GetRequiredService<MarketStore>();
        var gateway = services.GetRequiredService<MarketplaceStripe>();
        await store.FlagUncertain(cancellationToken);
        await store.ScheduleRechecks(cancellationToken);
        bool processed = false, settled = false;
        try { processed = await store.ProcessAsync(gateway, cancellationToken); }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
                settled = await store.SettleAsync(gateway, cancellationToken);
        }
        await store.ReserveShares(gateway, cancellationToken);
        var monitored = await store.CheckPayouts(gateway, cancellationToken);
        return processed || settled || monitored;
    }
}
