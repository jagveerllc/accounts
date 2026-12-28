using Accounts.Application.Abstractions;
using Accounts.Application.Accounts;
using Accounts.Application.Catalog;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Domain.ClaimSync;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Accounts.Application.ClaimSync;

/// <summary>This process's catalog, with who has no limits (<see cref="WithoutLimits"/>), and its start time.</summary>
public sealed class CatalogFingerprint(ProductCatalog catalog, IOptions<OperatorOptions> operators, TimeProvider time)
{
    private readonly string _unlimited = operators.Value.Unlimited is { Length: > 0 } people
        ? "+" + CatalogHash.OfPeople(people)
        : "";

    public string Value => catalog.Revision + _unlimited;

    public string Claims => catalog.ClaimsRevision + _unlimited;

    public DateTime ProcessStartedAt { get; } = time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// True when another process stored a different catalog (a rolling deploy): this one must not write claims, or old
    /// entitlements could land under a new claim revision. No stored fingerprint yet means go ahead.
    /// </summary>
    public async Task<bool> IsStaleAsync(IAccountsDbContext db, CancellationToken cancellationToken)
    {
        var stored = await db.SystemStates.AsNoTracking()
            .Where(s => s.Key == SystemState.CatalogFingerprint)
            .Select(s => s.Value)
            .FirstOrDefaultAsync(cancellationToken);
        return stored is not null && stored != Value;
    }
}

/// <summary>
/// Decides which catalog is current while processes with different ones run, and refreshes the claims when it changes.
/// <list type="bullet">
/// <item>The processes with the stored catalog keep its heartbeat fresh. Every other process stands aside meanwhile: no
/// claim syncs, no billing work (<see cref="CatalogFingerprint.IsStaleAsync"/>).</item>
/// <item>A process takes the catalog over when it started after the stored one was written (a rolling deploy), or when
/// the stored one's heartbeat is older than <see cref="HeartbeatTimeout"/> (a deploy that was rolled back: its processes
/// are gone).</item>
/// <item>When something a claim contains changed with it, every workspace's claim revision <c>v</c> goes up in the same
/// transaction, and then every account is queued for a claim sync (in batches; finished in the next round if this
/// process stops halfway).</item>
/// </list>
/// </summary>
/// <returns>How many accounts were queued (0 when no claim changed).</returns>
public sealed record RefreshClaimsForCatalogCommand(int BatchSize = 500) : IRequest<int>
{
    /// <summary>How long the processes with the stored catalog may be silent before another process takes over.</summary>
    public static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromMinutes(2);
}

public sealed class RefreshClaimsForCatalogCommandHandler : IRequestHandler<RefreshClaimsForCatalogCommand, int>
{
    private readonly IAccountsDbContext _db;
    private readonly CatalogFingerprint _fingerprint;
    private readonly OperationalMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly ILogger<RefreshClaimsForCatalogCommandHandler> _logger;

    public RefreshClaimsForCatalogCommandHandler(
        IAccountsDbContext db, CatalogFingerprint fingerprint, OperationalMetrics metrics, TimeProvider time,
        ILogger<RefreshClaimsForCatalogCommandHandler> logger)
    {
        _db = db;
        _fingerprint = fingerprint;
        _metrics = metrics;
        _time = time;
        _logger = logger;
    }

    public async Task<int> Handle(RefreshClaimsForCatalogCommand request, CancellationToken cancellationToken)
    {
        var (fingerprint, claims) = (_fingerprint.Value, _fingerprint.Claims);
        var now = _time.GetUtcNow().UtcDateTime;
        var stored = await FindAsync(SystemState.CatalogFingerprint, cancellationToken);
        if (stored?.Value == fingerprint)
        {
            await SetAsync(SystemState.CatalogHeartbeat, fingerprint, now, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
        }
        else
        {
            var writtenAt = _fingerprint.ProcessStartedAt;
            if (stored is not null && stored.UpdatedAt > _fingerprint.ProcessStartedAt)
            {
                // Only a heartbeat of that very catalog says its processes are gone: releases before the heartbeat
                // never write one.
                var heartbeat = await FindAsync(SystemState.CatalogHeartbeat, cancellationToken);
                if (heartbeat?.Value != stored.Value || heartbeat.UpdatedAt > now - RefreshClaimsForCatalogCommand.HeartbeatTimeout)
                {
                    if (!_metrics.CatalogStale)
                        _logger.LogWarning(
                            "A newer process stored another catalog; this one stands aside (no claim syncs, no billing work) while that one is alive");
                    _metrics.CatalogStale = true;
                    _db.ClearChanges();
                    return 0;
                }
                _logger.LogWarning(
                    "The newer process that stored another catalog hasn't been seen since {LastSeen:u} (a rolled-back deploy?); taking the catalog back",
                    heartbeat.UpdatedAt);
                writtenAt = now;
            }
            await StoreAsync(fingerprint, claims, writtenAt, now, cancellationToken);
        }
        _metrics.CatalogStale = false;
        _db.ClearChanges();

        if ((await FindAsync(SystemState.CatalogClaims, cancellationToken))?.Value == claims)
            return 0;
        _db.ClearChanges();
        var queued = await QueueEveryAccountAsync(request.BatchSize, now, cancellationToken);
        await SetAsync(SystemState.CatalogClaims, claims, now, cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        _db.ClearChanges();
        _logger.LogInformation("The catalog changed what claims contain; queued claim syncs for {Count} accounts", queued);
        return queued;
    }

    /// <summary>
    /// The fingerprint, its first heartbeat and any new claim revisions, together: claims written from now on carry the
    /// new <c>v</c>, and processes with another catalog stop writing.
    /// </summary>
    private Task<bool> StoreAsync(string fingerprint, string claims, DateTime writtenAt, DateTime now, CancellationToken cancellationToken) =>
        _db.InTransactionAsync(async ct =>
        {
            if ((await FindAsync(SystemState.CatalogClaims, ct))?.Value != claims)
            {
                await _db.Workspaces.ExecuteUpdateAsync(set => set.SetProperty(w => w.ClaimRevision, w => w.ClaimRevision + 1), ct);
                // Nobody's claims match a catalog until every account is queued.
                await SetAsync(SystemState.CatalogClaims, string.Empty, now, ct);
            }
            await SetAsync(SystemState.CatalogFingerprint, fingerprint, writtenAt, ct);
            await SetAsync(SystemState.CatalogHeartbeat, fingerprint, now, ct);
            await _db.SaveChangesAsync(ct);
            return true;
        }, cancellationToken);

    private async Task<int> QueueEveryAccountAsync(int batchSize, DateTime now, CancellationToken cancellationToken)
    {
        var queued = 0;
        string? after = null;
        for (;;)
        {
            var ids = await _db.Accounts.AsNoTracking()
                .Where(a => after == null || string.Compare(a.Id, after) > 0)
                .OrderBy(a => a.Id)
                .Select(a => a.Id)
                .Take(batchSize)
                .ToListAsync(cancellationToken);
            if (ids.Count == 0)
                return queued;
            foreach (var id in ids)
                _db.ClaimSyncRequests.Add(ClaimSyncRequest.For(id, now));
            await _db.SaveChangesAsync(cancellationToken);
            _db.ClearChanges();
            queued += ids.Count;
            after = ids[^1];
        }
    }

    private Task<SystemState?> FindAsync(string key, CancellationToken cancellationToken) =>
        _db.SystemStates.FirstOrDefaultAsync(s => s.Key == key, cancellationToken);

    private async Task SetAsync(string key, string value, DateTime at, CancellationToken cancellationToken)
    {
        if (await FindAsync(key, cancellationToken) is { } state)
            state.Set(value, at);
        else
            _db.SystemStates.Add(SystemState.Create(key, value, at));
    }
}

/// <summary>Runs <see cref="RefreshClaimsForCatalogCommand"/> at startup and every 30 seconds, one replica at a time.</summary>
public sealed class CatalogClaimsWorker : LeasedWorker
{
    public CatalogClaimsWorker(IServiceScopeFactory scopes, ILogger<CatalogClaimsWorker> logger) : base(scopes, logger)
    {
    }

    protected override string LeaseName => "catalog-claims";

    protected override TimeSpan Interval => TimeSpan.FromSeconds(30);

    protected override async Task<bool> RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await services.GetRequiredService<IMediator>().Send(new RefreshClaimsForCatalogCommand(), cancellationToken);
        return false;
    }
}
