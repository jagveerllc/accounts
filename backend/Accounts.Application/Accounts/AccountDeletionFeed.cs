using Accounts.Application.Abstractions;
using Accounts.Application.ClaimSync;
using Accounts.Domain.Accounts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Accounts.Application.Accounts;

/// <summary>
/// The account-deletion feed (<c>GET /v1/account-deletions</c>): every deleted account's subject, in commit order.
/// Each product reads it with its service client and erases what it holds about the person; entries are kept, so a
/// product may replay from any cursor.
/// </summary>
public sealed class AccountDeletionFeed(IAccountsDbContext db)
{
    /// <summary>The largest page (<c>limit</c>) the feed answers, and its default.</summary>
    public const int MaxPageSize = 100;

    /// <summary>Every event's <c>kind</c>.</summary>
    public const string AccountDeleted = "account_deleted";

    /// <returns>A page, or null if the reader is ahead of the retained feed.</returns>
    public async Task<AccountDeletionPage?> ReadAsync(long after, int limit, CancellationToken cancellationToken)
    {
        var events = await db.AccountDeletions.AsNoTracking()
            .Where(d => d.Id > after)
            .OrderBy(d => d.Id).Take(limit)
            .Select(d => new AccountDeletionEventDto(d.Id, d.Sub, AccountDeleted,
                new DateTimeOffset(DateTime.SpecifyKind(d.DeletedAt, DateTimeKind.Utc))))
            .ToListAsync(cancellationToken);
        if (events.Count > 0)
            return new AccountDeletionPage(events, events[^1].Id);

        // Only this unfiltered, retained feed can use its last row to detect a reader ahead after a restore.
        if (after > 0)
        {
            var head = await db.AccountDeletions.MaxAsync(d => (long?)d.Id, cancellationToken) ?? 0;
            if (after > head)
                return null;
        }
        return new AccountDeletionPage(events, after);
    }
}

public sealed record AccountDeletionEventDto(long Id, string Sub, string Kind, DateTimeOffset DeletedAt);

public sealed record AccountDeletionPage(IReadOnlyList<AccountDeletionEventDto> Events, long NextCursor);

public enum IdentityDeleteResult
{
    Deleted,

    /// <summary>The identity provider has no such user (deleted before): nothing left to do.</summary>
    NotFound
}

/// <summary>Deletes a user at the identity provider.</summary>
public interface IIdentityUserDeleter
{
    Task<IdentityDeleteResult> DeleteAsync(string sub, CancellationToken cancellationToken);
}

/// <summary>
/// Deletes the identity provider's user of each deleted account (the outbox side of <see cref="AccountDeletion"/>),
/// which also ends the person's sessions everywhere. Failures are retried with backoff, never given up; a user that
/// is already gone counts as deleted. Runs with the claim sync worker, which the deletion wakes.
/// </summary>
public sealed class IdentityDeletionProcessor(
    IAccountsDbContext db, IIdentityUserDeleter deleter, TimeProvider time, ILogger<IdentityDeletionProcessor> logger)
{
    public const int BatchSize = 20;

    /// <returns>How many deletions were tried.</returns>
    public async Task<int> ProcessDueAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var due = await db.AccountDeletions
            .Where(d => d.IdentityDeletedAt == null && d.IdentityNextAttemptAt <= now)
            .OrderBy(d => d.Id).Take(BatchSize)
            .ToListAsync(cancellationToken);
        foreach (var deletion in due)
        {
            try
            {
                var result = await deleter.DeleteAsync(deletion.Sub, cancellationToken);
                deletion.IdentityDeleted(time.GetUtcNow().UtcDateTime);
                logger.LogInformation("Deleted account {AccountId}: identity provider user {Result}", deletion.AccountId, result);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                var next = time.GetUtcNow().UtcDateTime + IdentityEventProcessor.RetryDelay(deletion.IdentityAttempts + 1);
                deletion.IdentityDeletionFailed(ex.Message, next);
                logger.LogWarning(ex, "Could not delete the identity provider user of deleted account {AccountId}; retrying",
                    deletion.AccountId);
            }
        }
        if (due.Count > 0)
            await db.SaveChangesAsync(cancellationToken);
        db.ClearChanges();
        return due.Count;
    }
}
