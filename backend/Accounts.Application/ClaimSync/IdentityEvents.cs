using System.Globalization;
using Accounts.Application.Abstractions;
using Accounts.Application.Accounts;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.ClaimSync;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Accounts.Application.ClaimSync;

/// <summary>A sign-in or registration in the identity provider's event log.</summary>
/// <param name="Time">Unix milliseconds.</param>
public sealed record IdentityEvent(string? Id, long Time, string Type, string? UserId);

/// <summary>A user as the identity provider has it.</summary>
public sealed record IdentityUser(string Sub, string? Email, bool EmailVerified, string? Name, string? Username);

/// <summary>Reads the identity provider's stored events (Keycloak: <c>GET /admin/realms/{realm}/events</c>).</summary>
public interface IIdentityEventSource
{
    /// <summary>REGISTER and LOGIN events at or after <paramref name="fromTime"/>, oldest first.</summary>
    Task<IReadOnlyList<IdentityEvent>> GetEventsAsync(long fromTime, int first, int max, CancellationToken cancellationToken);

    /// <returns>The user, or null when it no longer exists.</returns>
    Task<IdentityUser?> GetUserAsync(string sub, CancellationToken cancellationToken);
}

/// <summary>The <c>Keycloak:Events</c> configuration section.</summary>
public sealed class IdentityEventOptions
{
    public const string SectionName = "Keycloak:Events";

    /// <summary>Poll Keycloak's events. Default true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often to read new events. Default 2 seconds.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How far back the first read goes, before there is a cursor. Default 1 day.</summary>
    public TimeSpan InitialLookback { get; set; } = TimeSpan.FromDays(1);

    /// <summary>
    /// Each scan starts this much before the newest event seen, so events stored slightly out of order (clustered
    /// Keycloak, clock skew) aren't missed. Re-reading is harmless. Default 10 seconds.
    /// </summary>
    public TimeSpan Overlap { get; set; } = TimeSpan.FromSeconds(10);

    public int PageSize { get; set; } = 100;

    public int MaxPagesPerRound { get; set; } = 10;
}

/// <summary>
/// Provisions accounts for people who registered or signed in to the identity provider but never called the
/// control plane, so their first token gets a <c>workspaces</c> claim within seconds: for every user ID in new
/// REGISTER and LOGIN events without an account, it creates the account and its Personal workspace (which queues
/// the claim sync and wakes the claim sync worker). Accounts whose claim was never written get a sync queued too.
/// <para>
/// One user's failure never holds up the others: each user is provisioned in its own scope, failures are logged
/// (user ID and error type only) and kept in <see cref="IdentityProvisioningRetry"/> with backoff, and the cursor
/// always moves on. Idempotent: events are read from a stored cursor with some overlap, and known users are skipped.
/// </para>
/// </summary>
public sealed class IdentityEventProcessor
{
    public const string Source = "keycloak";

    private readonly IAccountsDbContext _db;
    private readonly IIdentityEventSource _events;
    private readonly IServiceScopeFactory _scopes;
    private readonly IdentityEventOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<IdentityEventProcessor> _logger;

    public IdentityEventProcessor(
        IAccountsDbContext db, IIdentityEventSource events, IServiceScopeFactory scopes,
        IOptions<IdentityEventOptions> options, TimeProvider time, ILogger<IdentityEventProcessor> logger)
    {
        _db = db;
        _events = events;
        _scopes = scopes;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    /// <returns>How many accounts were provisioned.</returns>
    public async Task<int> ProcessAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var cursor = await _db.IdentityEventCursors.FirstOrDefaultAsync(c => c.Source == Source, cancellationToken);
        if (cursor is null)
        {
            cursor = IdentityEventCursor.Start(Source, (now - _options.InitialLookback).ToUnixTimeMilliseconds(), now.UtcDateTime);
            _db.IdentityEventCursors.Add(cursor);
        }

        cursor.RecoverIfAhead(now, _options.InitialLookback);
        var through = now.ToUnixTimeMilliseconds();
        var from = cursor.LastEventTime - (long)_options.Overlap.TotalMilliseconds;
        // A full round can fit entirely inside the overlap window, even in one millisecond.
        // Resume at the final timestamp and skip only its already-read entries. A short page
        // ends the scan and restores the usual overlap for late-arriving events.
        var resume = await _db.SystemStates.FirstOrDefaultAsync(s => s.Key == SystemState.IdentityEventPage, cancellationToken);
        var first = 0;
        if (resume?.Value.Split(':') is [var start, var index] &&
            long.TryParse(start, NumberStyles.Integer, CultureInfo.InvariantCulture, out var timestamp) &&
            timestamp <= cursor.LastEventTime &&
            int.TryParse(index, NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
        {
            from = timestamp;
            first = offset;
        }
        var newest = cursor.LastEventTime;
        var boundary = from;
        var consumed = first;
        var full = false;
        var users = new HashSet<string>(StringComparer.Ordinal);
        var signIns = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var page = 0; page < Math.Max(1, _options.MaxPagesPerRound); page++)
        {
            var events = await _events.GetEventsAsync(from, first, _options.PageSize, cancellationToken);
            foreach (var e in events)
            {
                // The feed is ordered by time. A clock ahead on a provider node can be read
                // on the next poll, without moving our cursor past sign-ins on other nodes.
                if (e.Time > through)
                    break;
                if (e.Time > boundary)
                {
                    boundary = e.Time;
                    consumed = 0;
                }
                consumed++;
                if (e.Time <= 0)
                    continue;
                newest = Math.Max(newest, e.Time);
                if (string.IsNullOrWhiteSpace(e.UserId) || e.UserId.Length > Account.SubMaxLength || e.UserId.Contains('\0'))
                    continue;
                users.Add(e.UserId);
                signIns[e.UserId] = Math.Max(signIns.GetValueOrDefault(e.UserId), e.Time);
            }
            full = events.Count == _options.PageSize && events[^1].Time <= through;
            if (!full)
                break;
            first = checked(first + events.Count);
        }

        if (full)
        {
            var next = FormattableString.Invariant($"{boundary}:{consumed}");
            if (resume is null)
                _db.SystemStates.Add(SystemState.Create(SystemState.IdentityEventPage, next, now.UtcDateTime));
            else
                resume.Set(next, now.UtcDateTime);
        }
        else if (resume is not null)
            _db.SystemStates.Remove(resume);

        var retries = await _db.IdentityProvisioningRetries.ToListAsync(cancellationToken);
        var retryBySub = retries.ToDictionary(r => r.Sub, StringComparer.Ordinal);
        foreach (var retry in retries.Where(r => r.NextAttemptAt <= now.UtcDateTime && !users.Contains(r.Sub)))
            users.Add(retry.Sub);

        var userIds = users.ToArray();
        var known = await _db.Accounts.AsNoTracking()
            .Where(a => userIds.Contains(a.Sub))
            .Select(a => new { a.Id, a.Sub, a.ClaimSyncedAt, Deleted = a.DeletedAt != null })
            .ToListAsync(cancellationToken);
        var knownSubs = known.Select(a => a.Sub).ToHashSet(StringComparer.Ordinal);

        // Provisioned meanwhile (for example by an API call): nothing left to retry.
        foreach (var sub in knownSubs.Where(retryBySub.ContainsKey))
            _db.IdentityProvisioningRetries.Remove(retryBySub[sub]);

        var provisioned = 0;
        foreach (var sub in users.Where(u => !knownSubs.Contains(u)))
        {
            retryBySub.TryGetValue(sub, out var retry);
            if (retry is not null && retry.NextAttemptAt > now.UtcDateTime)
                continue; // waiting for its backoff, even though it signed in again

            try
            {
                if (await ProvisionAsync(sub, cancellationToken))
                    provisioned++;
                if (retry is not null)
                    _db.IdentityProvisioningRetries.Remove(retry);
            }
            catch (DomainException e) when (e.Code is "admission-required" or "admission-closed" or
                "admission-pending" or "admission-denied")
            {
                // A policy decision is a successful observation. A later sign-in can retry after approval.
                if (retry is not null)
                    _db.IdentityProvisioningRetries.Remove(retry);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                var error = ex.GetType().Name;
                var attempts = (retry?.Attempts ?? 0) + 1;
                var next = now.UtcDateTime + RetryDelay(attempts);
                if (retry is null)
                {
                    _db.IdentityProvisioningRetries.Add(IdentityProvisioningRetry.First(sub, error, now.UtcDateTime, next));
                }
                else
                {
                    retry.Failed(error, next);
                    if (retry.GaveUp)
                    {
                        _logger.LogWarning(
                            "Giving up provisioning an identity provider user after {Attempts} attempts ({Error}); " +
                            "the account will be created on its first API request", retry.Attempts, error);
                        _db.IdentityProvisioningRetries.Remove(retry);
                        continue;
                    }
                }
                _logger.LogWarning("Could not provision an identity provider user ({Error}); attempt {Attempt}, retrying",
                    error, attempts);
            }
        }

        // Accounts that exist but never got a claim (for example a sync that gave up because the user didn't
        // exist yet): queue one, unless one is already queued.
        // (A deleted account is known too, so its subject is never provisioned again, but it has no claim.)
        var neverSynced = known.Where(a => a.ClaimSyncedAt is null && !a.Deleted).Select(a => a.Id).ToList();
        if (neverSynced.Count > 0)
        {
            var queued = await _db.ClaimSyncRequests.Where(r => neverSynced.Contains(r.AccountId))
                .Select(r => r.AccountId).Distinct().ToListAsync(cancellationToken);
            foreach (var accountId in neverSynced.Except(queued))
                _db.ClaimSyncRequests.Add(ClaimSyncRequest.For(accountId, now.UtcDateTime));
        }

        await RecordSignInsAsync(signIns, cancellationToken);

        // Always move on: failed users are in the retry list, so no event needs to be read again.
        cursor.Advance(newest, _time.GetUtcNow().UtcDateTime);
        await _db.SaveChangesAsync(cancellationToken);

        if (provisioned > 0)
            _logger.LogInformation("Provisioned {Count} account(s) from identity provider events", provisioned);
        return provisioned;
    }

    /// <summary>
    /// Keeps each account's latest sign-in (members' "last active" in the account center). Accounts provisioned in
    /// this round are included, as they were saved in their own scope first.
    /// </summary>
    private async Task RecordSignInsAsync(Dictionary<string, long> signIns, CancellationToken cancellationToken)
    {
        if (signIns.Count == 0)
            return;
        var subs = signIns.Keys.ToList();
        var accounts = await _db.Accounts.Where(a => subs.Contains(a.Sub) && a.DeletedAt == null).ToListAsync(cancellationToken);
        foreach (var account in accounts)
            account.RecordSignIn(DateTimeOffset.FromUnixTimeMilliseconds(signIns[account.Sub]).UtcDateTime);
    }

    /// <summary>5 s, doubling, at most 30 minutes.</summary>
    public static TimeSpan RetryDelay(int attempts) =>
        TimeSpan.FromSeconds(Math.Min(5 * Math.Pow(2, Math.Clamp(attempts - 1, 0, 20)), 1800));

    /// <summary>Provisions one user in its own scope, so a failure leaves nothing half-tracked.</summary>
    /// <returns>False when the identity provider no longer has the user.</returns>
    private async Task<bool> ProvisionAsync(string sub, CancellationToken cancellationToken)
    {
        var user = await _events.GetUserAsync(sub, cancellationToken);
        if (user is null)
            return false;

        await using var scope = _scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMediator>().Send(
            new ProvisionAccountCommand(user.Sub, user.Email, user.EmailVerified, user.Name, user.Username),
            cancellationToken);
        return true;
    }
}

/// <summary>Reads Keycloak's events and provisions new accounts (<see cref="IdentityEventProcessor"/>).</summary>
public sealed class IdentityEventsWorker : LeasedWorker
{
    private readonly IdentityEventOptions _options;

    public IdentityEventsWorker(IServiceScopeFactory scopes, IOptions<IdentityEventOptions> options, ILogger<IdentityEventsWorker> logger)
        : base(scopes, logger) => _options = options.Value;

    protected override string LeaseName => "identity-events";

    protected override TimeSpan Interval => _options.PollInterval;

    protected override async Task<bool> RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await services.GetRequiredService<IdentityEventProcessor>().ProcessAsync(cancellationToken);
        return false;
    }
}

/// <summary>
/// Wakes the claim sync worker as soon as a sync is queued in this process, instead of at its next poll.
/// Other replicas still pick the work up at their poll interval.
/// </summary>
public sealed class ClaimSyncSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Wake()
    {
        try
        {
            if (_signal.CurrentCount == 0)
                _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already awake.
        }
    }

    /// <summary>Waits for <see cref="Wake"/> or <paramref name="timeout"/>, whichever comes first.</summary>
    public Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _signal.WaitAsync(timeout, cancellationToken);
}
