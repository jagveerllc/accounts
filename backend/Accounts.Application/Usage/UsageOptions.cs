namespace Accounts.Application.Usage;

/// <summary>The <c>Usage</c> configuration section: reservation timing, and what outlives an account.</summary>
public sealed class UsageOptions
{
    public const string SectionName = "Usage";

    /// <summary>How long a reservation holds its estimate before it is released automatically. Default 15 minutes.</summary>
    public TimeSpan ReservationLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The longest a reservation can live, extensions included (<c>POST .../extend</c>). Default 2 hours.
    /// </summary>
    public TimeSpan ReservationMaxLifetime { get; set; } = TimeSpan.FromHours(2);

    /// <summary>How often the worker looks for expired reservations. Default 30 seconds.</summary>
    public TimeSpan ExpirySweepInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Keep a hash of a deleted account's email address, with what it used of the month's free included usage, until the
    /// month ends. Off by default: the privacy policy has to say it.
    /// </summary>
    public bool RememberDeletedAccounts { get; set; }
}
