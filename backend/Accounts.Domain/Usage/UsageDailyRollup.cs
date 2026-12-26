namespace Accounts.Domain.Usage;

/// <summary>
/// The usage of one workspace summed per usage period, UTC day, product, meter and member: what the Usage page reads
/// instead of every <see cref="UsageRecord"/>. Each record is added in the same transaction that writes it, under the
/// workspace's ledger lock, so a rollup always equals the sum of its records.
/// </summary>
public sealed class UsageDailyRollup
{
    private UsageDailyRollup()
    {
    }

    public string WorkspaceId { get; private set; } = string.Empty;

    /// <summary>Start of the usage period the records belong to (a UTC day can hold the end of one and the start of the next).</summary>
    public DateTime PeriodStart { get; private set; }

    /// <summary>The UTC day the records were written.</summary>
    public DateOnly Day { get; private set; }

    public string Product { get; private set; } = string.Empty;

    /// <summary>The qualified meter key, as on the records.</summary>
    public string Meter { get; private set; } = string.Empty;

    public string AccountId { get; private set; } = string.Empty;

    public long AmountMicros { get; private set; }

    public decimal Quantity { get; private set; }

    public long RecordCount { get; private set; }

    public uint Version { get; private set; }

    /// <summary>The UTC day of <paramref name="at"/>.</summary>
    public static DateOnly DayOf(DateTime at) =>
        DateOnly.FromDateTime(at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : at);

    /// <summary>An empty rollup for the key <paramref name="record"/> falls under; <see cref="Add"/> it next.</summary>
    public static UsageDailyRollup For(UsageRecord record) =>
        new()
        {
            WorkspaceId = record.WorkspaceId,
            PeriodStart = record.PeriodStart,
            Day = DayOf(record.CreatedAt),
            Product = record.Product,
            Meter = record.Meter,
            AccountId = record.AccountId
        };

    /// <summary>True when <paramref name="record"/> belongs in this rollup.</summary>
    public bool Covers(UsageRecord record) =>
        WorkspaceId == record.WorkspaceId && PeriodStart == record.PeriodStart && Day == DayOf(record.CreatedAt) &&
        Product == record.Product && Meter == record.Meter && AccountId == record.AccountId;

    public void Add(UsageRecord record)
    {
        if (!Covers(record))
            throw new InvalidOperationException("The usage record belongs to another rollup.");
        AmountMicros += record.AmountMicros;
        Quantity += record.Quantity;
        RecordCount++;
        Version++;
    }
}
