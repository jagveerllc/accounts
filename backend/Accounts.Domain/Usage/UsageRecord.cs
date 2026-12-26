using Accounts.Domain.Common;

namespace Accounts.Domain.Usage;

/// <summary>
/// One charge in the ledger, attributed to a workspace, product, member and meter (saas-design.md 12.5). Written when a
/// reservation is committed.
/// </summary>
public sealed class UsageRecord
{
    private UsageRecord()
    {
    }

    public string Id { get; private set; } = string.Empty;

    public string WorkspaceId { get; private set; } = string.Empty;

    public string Product { get; private set; } = string.Empty;

    public string ClientId { get; private set; } = string.Empty;

    public string AccountId { get; private set; } = string.Empty;

    public string Meter { get; private set; } = string.Empty;

    public decimal Quantity { get; private set; }

    public long AmountMicros { get; private set; }

    public long IncludedMicros { get; private set; }

    public long CreditMicros { get; private set; }

    public long OnDemandMicros { get; private set; }

    /// <summary>The billed part of <see cref="OnDemandMicros"/> (reported to Stripe's meter).</summary>
    public long OnDemandBilledMicros { get; private set; }

    /// <summary>Start of the usage period the charge belongs to.</summary>
    public DateTime PeriodStart { get; private set; }

    public DateTime CreatedAt { get; private set; }

    /// <summary>The reservation this commits.</summary>
    public string? ReservationId { get; private set; }

    public static UsageRecord Create(
        string workspaceId, string product, string clientId, string accountId, string meter, decimal quantity,
        UsageCharge charge, DateTime periodStart, DateTime now, string reservationId) =>
        new()
        {
            Id = Ids.New(Ids.UsageRecord, now),
            WorkspaceId = workspaceId,
            Product = product,
            ClientId = clientId,
            AccountId = accountId,
            Meter = meter,
            Quantity = quantity,
            AmountMicros = charge.AmountMicros,
            IncludedMicros = charge.IncludedMicros,
            CreditMicros = charge.CreditMicros,
            OnDemandMicros = charge.OnDemandMicros,
            OnDemandBilledMicros = charge.OnDemandBilledMicros,
            PeriodStart = periodStart,
            CreatedAt = now,
            ReservationId = reservationId
        };
}
