using Accounts.Application.Abstractions;
using Accounts.Application.Accounts;
using Accounts.Application.Commerce;
using Accounts.Application.Common;
using Accounts.Application.Connectors;
using Accounts.Application.Entitlements;
using Accounts.Application.Joining;
using Accounts.Application.Moderation;
using Accounts.Application.Profiles;
using Accounts.Application.Usage;
using Accounts.Application.Workspaces;
using Jagveer.Platform.Runtime.Hosting;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Accounts.Application.ClaimSync;

/// <summary>The <c>Worker</c> configuration section.</summary>
public sealed class WorkerOptions
{
    public const string SectionName = "Worker";

    /// <summary>Run the background workers (claim sync, billing, maintenance and the others) in this process. Default true.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Base for the in-process workers. Each round runs under a named lease, so with several API replicas only one
/// does the work at a time; the others skip the round. Rounds run, failures and the last successful round are
/// counted per worker (by lease name) for <c>GET /metrics</c>.
/// </summary>
public abstract class LeasedWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;

    protected LeasedWorker(IServiceScopeFactory scopes, ILogger logger)
    {
        _scopes = scopes;
        Tries = new FailedTries(TimeProvider.System, logger);
    }

    /// <summary>Logs what failed and is tried again next round.</summary>
    protected FailedTries Tries { get; }

    protected abstract string LeaseName { get; }

    /// <summary>The worker's name in logs and metrics: its lease's.</summary>
    public string Name => LeaseName;

    protected abstract TimeSpan Interval { get; }

    /// <returns>True when there may be more work right away.</returns>
    protected abstract Task<bool> RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken);

    /// <summary>Waits before the next round. Default: <see cref="Interval"/>.</summary>
    protected virtual Task WaitForNextRoundAsync(CancellationToken cancellationToken) => Task.Delay(Interval, cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting (and migrations finish) before the first round.
        await Task.Yield();
        OperationalMetrics? metrics;
        TimeProvider time;
        await using (var root = _scopes.CreateAsyncScope())
        {
            metrics = root.ServiceProvider.GetService<OperationalMetrics>();
            time = root.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
        }

        var round = $"finish the round of the worker {LeaseName}";
        while (!stoppingToken.IsCancellationRequested)
        {
            var more = false;
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                var lease = scope.ServiceProvider.GetRequiredService<IWorkerLease>();
                await using var handle = await lease.TryAcquireAsync(LeaseName, stoppingToken);
                if (handle is not null)
                {
                    metrics?.WorkerRound(LeaseName);
                    more = await RunOnceAsync(scope.ServiceProvider, stoppingToken);
                    metrics?.WorkerSucceeded(LeaseName, time.GetUtcNow());
                    Tries.Worked(round);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                metrics?.WorkerFailure(LeaseName);
                Tries.Failed(round, ex);
            }

            if (!more)
            {
                try
                {
                    await WaitForNextRoundAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}

/// <summary>
/// Writes queued <c>workspaces</c> claims to the identity provider, and deletes the identity provider users of
/// deleted accounts.
/// </summary>
public sealed class ClaimSyncWorker : LeasedWorker
{
    private readonly ClaimSyncOptions _options;
    private readonly ClaimSyncSignal _signal;

    public ClaimSyncWorker(
        IServiceScopeFactory scopes, IOptions<ClaimSyncOptions> options, ClaimSyncSignal signal, ILogger<ClaimSyncWorker> logger)
        : base(scopes, logger)
    {
        _options = options.Value;
        _signal = signal;
    }

    protected override string LeaseName => "claim-sync";

    protected override TimeSpan Interval => _options.PollInterval;

    /// <summary>Runs again at the poll interval, or as soon as a sync is queued in this process.</summary>
    protected override Task WaitForNextRoundAsync(CancellationToken cancellationToken) =>
        _signal.WaitAsync(Interval, cancellationToken);

    protected override async Task<bool> RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var processed = await services.GetRequiredService<ClaimSyncProcessor>().ProcessDueAsync(cancellationToken);
        // Deleted accounts' identity provider users: woken by the same signal (a deletion queues claim syncs).
        var deleted = await services.GetRequiredService<IdentityDeletionProcessor>().ProcessDueAsync(cancellationToken);
        return processed >= _options.BatchSize || deleted >= IdentityDeletionProcessor.BatchSize;
    }
}

/// <summary>
/// Housekeeping, one step after the other. A step that fails is logged and counted and doesn't stop the others:
/// <list type="bullet">
/// <item>releases the holds of reservations that were neither committed nor released in time;</item>
/// <item>ends operator access whose time is up;</item>
/// <item>tells the moderators about waiting reports;</item>
/// <item>deletes reservations that ended long ago, last month's usage of deleted accounts, old activity entries, ended
/// invitations and invite links, the copies and reports of cases closed long ago, and expired connector grants.</item>
/// </list>
/// </summary>
public sealed class MaintenanceWorker : LeasedWorker
{
    private const int BatchSize = 100;
    private readonly UsageOptions _options;
    private readonly ILogger<MaintenanceWorker> _logger;

    public MaintenanceWorker(IServiceScopeFactory scopes, IOptions<UsageOptions> options, ILogger<MaintenanceWorker> logger)
        : base(scopes, logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    protected override string LeaseName => "maintenance";

    protected override TimeSpan Interval => _options.ExpirySweepInterval;

    protected override Task<bool> RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        RunStepsAsync(services, cancellationToken);

    /// <summary>One round.</summary>
    /// <returns>True when a batch was full, so there may be more right away.</returns>
    /// <exception cref="AggregateException">After the last step, when any failed.</exception>
    public async Task<bool> RunStepsAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var mediator = services.GetRequiredService<IMediator>();
        (string What, bool MayHaveMore, Func<Task<int>> Run)[] steps =
        [
            ("expired usage reservations released", true, () => mediator.Send(new ExpireReservationsCommand(BatchSize), cancellationToken)),
            ("workspaces whose operator access ended", false, () => services.GetRequiredService<OperatorAccess>().ExpireAsync(cancellationToken)),
            ("old usage reservations deleted", false, () => mediator.Send(new PruneReservationsCommand(), cancellationToken)),
            ("remembered usage of deleted accounts forgotten", false, () => mediator.Send(new PruneDeletedAccountUsagesCommand(), cancellationToken)),
            ("old activity entries deleted", false, () => mediator.Send(new PruneWorkspaceActivityCommand(), cancellationToken)),
            ("ended invitations and invite links deleted", false, () => mediator.Send(new PruneEndedInvitationsCommand(), cancellationToken)),
            ("moderators told about waiting reports", false, () => mediator.Send(new RemindModeratorsCommand(), cancellationToken)),
            ("operators told about waiting marketplace work", false, () => mediator.Send(new RemindOperatorsCommand(), cancellationToken)),
            ("closed cases without their copy and reports", true, () => mediator.Send(new PruneReportsCommand(BatchSize), cancellationToken)),
            ("old changes of deleted profiles forgotten", false, () => mediator.Send(new PruneProfileChangesCommand(), cancellationToken)),
            ("expired connector grants deleted", true, () => mediator.Send(new PruneExpiredConnectorsCommand(BatchSize), cancellationToken))
        ];
        var more = false;
        List<Exception> failures = [];
        foreach (var (what, mayHaveMore, run) in steps)
        {
            try
            {
                var count = await run();
                if (count > 0)
                    _logger.LogInformation("Maintenance: {Count} {What}", count, what);
                more |= mayHaveMore && count >= BatchSize;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failures.Add(ex);
                services.GetRequiredService<IAccountsDbContext>().ClearChanges();
            }
        }
        // The round counts as failed (accounts_worker_failures_total) and is logged with every failure.
        return failures.Count == 0 ? more : throw new AggregateException("Some maintenance steps failed.", failures);
    }
}
