namespace Accounts.Domain.ClaimSync;

/// <summary>
/// How far the identity provider's event log has been read (sign-ins and registrations), so new accounts are
/// provisioned without waiting for their first control-plane request.
/// </summary>
public sealed class IdentityEventCursor
{
    private IdentityEventCursor()
    {
    }

    /// <summary>The event source, e.g. <c>keycloak</c>.</summary>
    public string Source { get; private set; } = string.Empty;

    /// <summary>Time (Unix milliseconds) of the newest event processed.</summary>
    public long LastEventTime { get; private set; }

    public DateTime UpdatedAt { get; private set; }

    public static IdentityEventCursor Start(string source, long eventTime, DateTime now) =>
        new() { Source = source, LastEventTime = eventTime, UpdatedAt = now };

    /// <summary>Recover a cursor written by a poll that trusted a future event timestamp.</summary>
    public void RecoverIfAhead(DateTimeOffset now, TimeSpan lookback)
    {
        if (LastEventTime > now.ToUnixTimeMilliseconds())
            LastEventTime = (now - lookback).ToUnixTimeMilliseconds();
    }

    /// <summary>Moves forward to <paramref name="eventTime"/>; never backwards.</summary>
    public void Advance(long eventTime, DateTime now)
    {
        if (eventTime > LastEventTime)
            LastEventTime = eventTime;
        UpdatedAt = now;
    }
}

/// <summary>
/// A user from the identity provider's events whose account couldn't be provisioned yet (the identity provider
/// was unreachable, or the database failed). Retried with backoff until it works or the attempts run out.
/// </summary>
public sealed class IdentityProvisioningRetry
{
    public const int MaxAttempts = 20;

    private IdentityProvisioningRetry()
    {
    }

    /// <summary>The identity provider's user ID.</summary>
    public string Sub { get; private set; } = string.Empty;

    public int Attempts { get; private set; }

    public DateTime FirstFailedAt { get; private set; }

    public DateTime NextAttemptAt { get; private set; }

    /// <summary>The kind of failure (an exception type), never profile data.</summary>
    public string LastError { get; private set; } = string.Empty;

    public bool GaveUp => Attempts >= MaxAttempts;

    public static IdentityProvisioningRetry First(string sub, string error, DateTime now, DateTime nextAttemptAt) =>
        new() { Sub = sub, Attempts = 1, FirstFailedAt = now, NextAttemptAt = nextAttemptAt, LastError = Short(error) };

    public void Failed(string error, DateTime nextAttemptAt)
    {
        Attempts++;
        NextAttemptAt = nextAttemptAt;
        LastError = Short(error);
    }

    private static string Short(string error) => error.Length > 200 ? error[..200] : error;
}
