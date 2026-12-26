using Accounts.Application.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Accounts.Application.ClaimSync;

/// <summary>
/// Drains the claim sync outbox: for each queued account, computes the per-product claims from current data and
/// writes them. Because the claims are recomputed from the database each time, processing is idempotent and the
/// newest state always wins. Exactly the rows that were read are deleted, so rows committed while a sync runs
/// (whatever their IDs) stay queued for the next round. Failures are retried with exponential backoff, and the
/// account records the last sync time and error.
/// </summary>
public sealed class ClaimSyncProcessor
{
    private readonly IAccountsDbContext _db;
    private readonly WorkspacesClaimBuilder _builder;
    private readonly Catalog.ProductCatalog _catalog;
    private readonly IClaimWriter _writer;
    private readonly ClaimSyncOptions _options;
    private readonly TimeProvider _time;
    private readonly CatalogFingerprint _fingerprint;
    private readonly ILogger<ClaimSyncProcessor> _logger;

    public ClaimSyncProcessor(
        IAccountsDbContext db, WorkspacesClaimBuilder builder, Catalog.ProductCatalog catalog, IClaimWriter writer,
        IOptions<ClaimSyncOptions> options, TimeProvider time, CatalogFingerprint fingerprint, ILogger<ClaimSyncProcessor> logger)
    {
        _fingerprint = fingerprint;
        _db = db;
        _builder = builder;
        _catalog = catalog;
        _writer = writer;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    /// <returns>How many accounts were processed (synced or failed); 0 when postponed for another catalog.</returns>
    public async Task<int> ProcessDueAsync(CancellationToken cancellationToken)
    {
        // During a rolling deploy with a new catalog, only processes with the stored catalog write claims.
        if (await _fingerprint.IsStaleAsync(_db, cancellationToken))
        {
            _logger.LogDebug("Claim syncs postponed: another process stored a different catalog");
            return 0;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var batch = Math.Max(1, _options.BatchSize);
        var rows = await _db.ClaimSyncRequests.AsNoTracking()
            .Where(r => r.NextAttemptAt <= now)
            .OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.AccountId })
            .Take(batch * 20)
            .ToListAsync(cancellationToken);

        var accounts = rows.GroupBy(r => r.AccountId).Take(batch).ToList();
        foreach (var account in accounts)
        {
            await SyncAccountAsync(account.Key, account.Select(r => r.Id).ToList(), cancellationToken);
            _db.ClearChanges();
        }
        return accounts.Count;
    }

    private async Task SyncAccountAsync(string accountId, IReadOnlyList<long> rowIds, CancellationToken cancellationToken)
    {
        var account = await _db.Accounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        string? error = null;
        var done = true;
        var postponed = false;
        try
        {
            // A deleted account has no claim to write: its identity provider user is deleted (IdentityDeletionProcessor).
            if (account is { IsDeleted: false })
            {
                var claim = await _builder.BuildAsync(accountId, cancellationToken);
                var claims = WorkspacesClaimBuilder.SerializeByProduct(_catalog.Products.Keys, claim);
                var result = await _writer.WriteAsync(account.Sub, claims, cancellationToken);
                if (result == ClaimWriteResult.Retry)
                {
                    done = false;
                    postponed = true;
                    error = "The user's profile changed during the write; trying again.";
                    _logger.LogInformation("Claim sync for account {AccountId}: the user changed during the write; retrying next round", accountId);
                }
                else if (result == ClaimWriteResult.UserNotFound)
                {
                    error = "The identity provider has no user with this subject.";
                    _logger.LogWarning("Claim sync for account {AccountId}: the identity provider has no such user", accountId);
                }
                else
                {
                    _logger.LogDebug("Claim sync for account {AccountId}: {Result}", accountId, result);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            done = false;
            error = ex.Message;
            _logger.LogWarning(ex, "Claim sync for account {AccountId} failed; it will be retried", accountId);
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var rows = await _db.ClaimSyncRequests.Where(r => rowIds.Contains(r.Id)).ToListAsync(cancellationToken);
        if (done)
        {
            _db.ClaimSyncRequests.RemoveRange(rows);
        }
        else if (postponed)
        {
            foreach (var row in rows)
                row.Postpone(error!, now);
        }
        else
        {
            var attempts = rows.Count == 0 ? 1 : rows.Max(r => r.Attempts) + 1;
            var next = now + _options.RetryDelay(attempts, Random.Shared.NextDouble());
            foreach (var row in rows)
                row.RecordFailure(error!, next);
        }

        if (!postponed && account is { IsDeleted: false })
            account.RecordClaimSync(now, error);
        await _db.SaveChangesAsync(cancellationToken);
    }
}
