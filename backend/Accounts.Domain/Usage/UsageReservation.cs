using Accounts.Domain.Common;

namespace Accounts.Domain.Usage;

public enum ReservationStatus
{
    /// <summary>Holding its estimate against the usage pool.</summary>
    Active,

    /// <summary>Committed: the actual usage was charged.</summary>
    Committed,

    /// <summary>Released by the app without charge.</summary>
    Released,

    /// <summary>Not committed or released in time; the worker released its hold.</summary>
    Expired
}

/// <summary>
/// A hold on the usage pool before a metered action (saas-design.md 12.13). The app commits the actual quantity or releases
/// it; otherwise it expires and the hold is released automatically.
/// </summary>
public sealed class UsageReservation
{
    private UsageReservation()
    {
    }

    public string Id { get; private set; } = string.Empty;

    public string WorkspaceId { get; private set; } = string.Empty;

    public string Product { get; private set; } = string.Empty;

    /// <summary>The service client that made the reservation.</summary>
    public string ClientId { get; private set; } = string.Empty;

    public string AccountId { get; private set; } = string.Empty;

    public string Meter { get; private set; } = string.Empty;

    public decimal Quantity { get; private set; }

    public long HoldMicros { get; private set; }

    public string IdempotencyKey { get; private set; } = string.Empty;

    public ReservationStatus Status { get; private set; }

    public DateTime CreatedAt { get; private set; }

    public DateTime ExpiresAt { get; private set; }

    public DateTime? CompletedAt { get; private set; }

    public decimal? CommittedQuantity { get; private set; }

    public long? ChargedMicros { get; private set; }

    public string? UsageRecordId { get; private set; }

    public static UsageReservation Create(
        string workspaceId, string product, string clientId, string accountId, string meter, decimal quantity,
        long holdMicros, string idempotencyKey, DateTime now, TimeSpan lifetime) =>
        new()
        {
            Id = Ids.New(Ids.Reservation, now),
            WorkspaceId = workspaceId,
            Product = product,
            ClientId = clientId,
            AccountId = accountId,
            Meter = meter,
            Quantity = quantity,
            HoldMicros = holdMicros,
            IdempotencyKey = idempotencyKey,
            Status = ReservationStatus.Active,
            CreatedAt = now,
            ExpiresAt = now + lifetime
        };

    /// <summary>True when a retried reservation request carries the same details as this one.</summary>
    public bool Matches(string workspaceId, string accountId, string meter, decimal quantity) =>
        WorkspaceId == workspaceId && AccountId == accountId && Meter == meter && Quantity == quantity;

    public void MarkCommitted(decimal quantity, long chargedMicros, string usageRecordId, DateTime now)
    {
        if (Status is not (ReservationStatus.Active or ReservationStatus.Expired))
            throw new InvalidOperationException($"A {Status} reservation can't be committed.");
        Status = ReservationStatus.Committed;
        CommittedQuantity = quantity;
        ChargedMicros = chargedMicros;
        UsageRecordId = usageRecordId;
        CompletedAt = now;
    }

    /// <summary>Moves the expiry to <paramref name="until"/> when that is later (never earlier).</summary>
    public void ExtendTo(DateTime until)
    {
        if (Status != ReservationStatus.Active)
            throw new InvalidOperationException($"A {Status} reservation can't be extended.");
        if (until > ExpiresAt)
            ExpiresAt = until;
    }

    public void MarkReleased(DateTime now)
    {
        if (Status != ReservationStatus.Active)
            throw new InvalidOperationException($"A {Status} reservation can't be released.");
        Status = ReservationStatus.Released;
        CompletedAt = now;
    }

    public void MarkExpired(DateTime now)
    {
        if (Status != ReservationStatus.Active)
            throw new InvalidOperationException($"A {Status} reservation can't expire.");
        Status = ReservationStatus.Expired;
        CompletedAt = now;
    }
}
