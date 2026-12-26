using Jagveer.Platform.Runtime.Hosting;
using Microsoft.Extensions.Logging;

namespace Accounts.Application.Billing;

/// <summary>
/// When the billing worker's outboxes (meter reports, duplicate subscriptions, Stripe customer updates) try a failed
/// Stripe call again: 30 seconds, doubling to an hour.
/// </summary>
public static class BillingRetry
{
    public static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(3600, 30 * Math.Pow(2, Math.Clamp(attempt - 1, 0, 10))));

    /// <summary>
    /// How to log a failed attempt at something that costs somebody money until it is done: a warning while it can mend
    /// itself, and a call for a person after seven waits, about an hour.
    /// </summary>
    public static (LogLevel Level, EventId Event) Severity(int attempts) =>
        attempts > 7 ? (LogLevel.Error, LogEvents.CorrectByHand) : (LogLevel.Warning, default);
}
