namespace Accounts.Application.ClaimSync;

/// <summary>The <c>ClaimSync</c> configuration section.</summary>
public sealed class ClaimSyncOptions
{
    public const string SectionName = "ClaimSync";

    /// <summary>How often the worker looks for queued accounts. Default 2 seconds.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Accounts synced per round. Default 50.</summary>
    public int BatchSize { get; set; } = 50;

    /// <summary>First retry delay after a failure; doubles each attempt. Default 5 seconds.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Longest retry delay. Default 30 minutes.</summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>The delay before retry number <paramref name="attempt"/> (1-based), with up to 20% jitter.</summary>
    public TimeSpan RetryDelay(int attempt, double jitter)
    {
        var exponent = Math.Clamp(attempt - 1, 0, 20);
        var delay = RetryBaseDelay.TotalMilliseconds * Math.Pow(2, exponent);
        delay = Math.Min(delay, RetryMaxDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(delay * (1 + 0.2 * Math.Clamp(jitter, 0, 1)));
    }
}

public enum ClaimWriteResult
{
    /// <summary>The attribute was updated.</summary>
    Written,

    /// <summary>The attribute already had this value; nothing was written.</summary>
    Unchanged,

    /// <summary>The identity provider has no such user (deleted there). Not retried.</summary>
    UserNotFound,

    /// <summary>
    /// The user's profile changed between the read and the write, so nothing was written (the write would have put
    /// back the old values). Tried again in the next round.
    /// </summary>
    Retry
}

/// <summary>
/// Writes an account's per-product <c>workspaces</c> claims to the identity provider. Must be idempotent.
/// </summary>
public interface IClaimWriter
{
    /// <param name="claimsByProduct">Product key to that product's claim JSON.</param>
    Task<ClaimWriteResult> WriteAsync(
        string sub, IReadOnlyDictionary<string, string> claimsByProduct, CancellationToken cancellationToken);
}
