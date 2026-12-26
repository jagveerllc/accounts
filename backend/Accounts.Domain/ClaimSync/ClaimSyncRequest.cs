using Accounts.Domain.Common;

namespace Accounts.Domain.ClaimSync;

/// <summary>
/// Outbox row: the <c>workspaces</c> claim of <see cref="AccountId"/> must be recomputed and written to the
/// identity provider. Rows are added in the same transaction as the change that caused them; an account can
/// have several, and the worker handles them together.
/// </summary>
public sealed class ClaimSyncRequest
{
    private ClaimSyncRequest()
    {
    }

    public long Id { get; private set; }

    public string AccountId { get; private set; } = string.Empty;

    public DateTime EnqueuedAt { get; private set; }

    /// <summary>Not processed before this time (backoff after a failure).</summary>
    public DateTime NextAttemptAt { get; private set; }

    public int Attempts { get; private set; }

    public string? LastError { get; private set; }

    public static ClaimSyncRequest For(string accountId, DateTime now) =>
        new() { AccountId = accountId, EnqueuedAt = now, NextAttemptAt = now };

    /// <summary>Tries again in the next round without counting a failure (the user changed during the write).</summary>
    public void Postpone(string reason, DateTime nextAttemptAt)
    {
        LastError = StoredText.Clip(reason, 2000);
        NextAttemptAt = nextAttemptAt;
    }

    public void RecordFailure(string error, DateTime nextAttemptAt)
    {
        Attempts++;
        LastError = StoredText.Clip(error, 2000);
        NextAttemptAt = nextAttemptAt;
    }
}
