using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Domain.Common;
using Accounts.Domain.Usage;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Usage;

/// <summary>
/// A meter's usage in a period: the summed quantity (in the catalog's <c>Unit</c> for the meter), how many charges and
/// their cost. <c>Unit</c> is empty and <c>Description</c> null for a meter the catalog no longer has.
/// </summary>
public sealed record UsageByMeterDto(
    string Product, string ProductName, string Meter, string Unit, string? Description, decimal Quantity, long Records, string Usd);

public sealed record UsageDayProductDto(string Product, string Usd);

/// <summary>One UTC day with usage: its total and the part of each product (only products with usage that day).</summary>
public sealed record UsageDayDto(DateOnly Day, string Usd, IReadOnlyList<UsageDayProductDto> ByProduct);

/// <summary>
/// Writes and reads <see cref="UsageDailyRollup"/>s: the Usage page's totals come from them, so it stays as fast for
/// a busy team as for a quiet one (every AI call is a usage record; a day of one member's calls is one rollup).
/// </summary>
public static class UsageRollups
{
    /// <summary>
    /// Adds <paramref name="record"/> and counts it in its daily rollup, both saved by the caller's next
    /// <c>SaveChangesAsync</c>, in one transaction. Call it under the workspace's ledger lock
    /// (<see cref="IAccountsDbContext.WithLockedLedgerAsync{T}"/>), which orders every write to a workspace's rollups.
    /// </summary>
    public static async Task AddUsageRecordAsync(this IAccountsDbContext db, UsageRecord record, CancellationToken cancellationToken)
    {
        db.UsageRecords.Add(record);
        var day = UsageDailyRollup.DayOf(record.CreatedAt);
        var rollup = db.UsageDailyRollups.Local.FirstOrDefault(r => r.Covers(record))
            ?? await db.UsageDailyRollups.FirstOrDefaultAsync(r =>
                r.WorkspaceId == record.WorkspaceId && r.PeriodStart == record.PeriodStart && r.Day == day &&
                r.Product == record.Product && r.Meter == record.Meter && r.AccountId == record.AccountId, cancellationToken);
        if (rollup is null)
        {
            rollup = UsageDailyRollup.For(record);
            db.UsageDailyRollups.Add(rollup);
        }
        rollup.Add(record);
    }

    /// <summary>The rollups of a workspace's period: everyone's, or only <paramref name="accountId"/>'s.</summary>
    public static IQueryable<UsageDailyRollup> Of(IAccountsDbContext db, string workspaceId, string? accountId)
    {
        var rollups = db.UsageDailyRollups.AsNoTracking().Where(r => r.WorkspaceId == workspaceId);
        return accountId is null ? rollups : rollups.Where(r => r.AccountId == accountId);
    }

    /// <summary>Starts of the periods before <paramref name="before"/> with usage, newest first.</summary>
    public static async Task<List<DateTime>> EarlierPeriodsAsync(
        IAccountsDbContext db, string workspaceId, string? accountId, DateTime before, int count, CancellationToken cancellationToken)
    {
        var starts = await Of(db, workspaceId, accountId).Where(r => r.PeriodStart < before).Select(r => r.PeriodStart)
            .Distinct().OrderByDescending(start => start).Take(count).ToListAsync(cancellationToken);
        return starts.Select(start => DateTime.SpecifyKind(start, DateTimeKind.Utc)).ToList();
    }

    /// <summary>
    /// A period's usage by product, member, meter and day, from its rollups. Lists are ordered by cost (then key);
    /// days oldest first, only those with usage.
    /// </summary>
    public static async Task<UsageTotals> ReadAsync(
        IAccountsDbContext db, ProductCatalog catalog, string workspaceId, string? accountId, DateTime periodStart,
        CancellationToken cancellationToken)
    {
        var rollups = Of(db, workspaceId, accountId).Where(r => r.PeriodStart == periodStart);
        var byDay = await rollups.GroupBy(r => new { r.Day, r.Product })
            .Select(g => new { g.Key.Day, g.Key.Product, Micros = g.Sum(r => r.AmountMicros) })
            .ToListAsync(cancellationToken);
        var byMember = await rollups.GroupBy(r => r.AccountId)
            .Select(g => new { AccountId = g.Key, Micros = g.Sum(r => r.AmountMicros) })
            .ToListAsync(cancellationToken);
        var byMeter = await rollups.GroupBy(r => new { r.Product, r.Meter })
            .Select(g => new
            {
                g.Key.Product, g.Key.Meter, Micros = g.Sum(r => r.AmountMicros), Records = g.Sum(r => r.RecordCount),
                Quantity = g.Sum(r => r.Quantity)
            })
            .ToListAsync(cancellationToken);

        var accountIds = byMember.Select(m => m.AccountId).ToList();
        var accounts = await db.Accounts.AsNoTracking().Where(a => accountIds.Contains(a.Id))
            .Select(a => new { a.Id, a.Name, a.Email })
            .ToDictionaryAsync(a => a.Id, cancellationToken);
        string ProductName(string key) => catalog.FindProduct(key)?.Name ?? key;

        var products = byDay.GroupBy(d => d.Product)
            .Select(g => (Product: g.Key, Micros: g.Sum(d => d.Micros)))
            .OrderByDescending(p => p.Micros).ThenBy(p => p.Product, StringComparer.Ordinal)
            .ToList();
        return new UsageTotals(
            products.Sum(p => p.Micros),
            products.Select(p => new UsageByProductDto(p.Product, ProductName(p.Product), Money.FormatUsd(p.Micros))).ToList(),
            byMember.OrderByDescending(m => m.Micros).ThenBy(m => m.AccountId, StringComparer.Ordinal)
                .Select(m => new UsageByMemberDto(m.AccountId, accounts.GetValueOrDefault(m.AccountId)?.Name ?? "",
                    accounts.GetValueOrDefault(m.AccountId)?.Email ?? "", Money.FormatUsd(m.Micros)))
                .ToList(),
            byMeter.OrderByDescending(m => m.Micros).ThenBy(m => m.Product, StringComparer.Ordinal)
                .ThenBy(m => m.Meter, StringComparer.Ordinal)
                .Select(m =>
                {
                    var meter = catalog.FindMeter(m.Product, m.Meter);
                    return new UsageByMeterDto(m.Product, ProductName(m.Product), m.Meter, meter?.Unit ?? "",
                        meter?.Description, m.Quantity, m.Records, Money.FormatUsd(m.Micros));
                })
                .ToList(),
            byDay.GroupBy(d => d.Day).OrderBy(g => g.Key)
                .Select(g => new UsageDayDto(g.Key, Money.FormatUsd(g.Sum(d => d.Micros)),
                    g.OrderBy(d => d.Product, StringComparer.Ordinal)
                        .Select(d => new UsageDayProductDto(d.Product, Money.FormatUsd(d.Micros))).ToList()))
                .ToList());
    }
}

/// <summary>What <see cref="UsageRollups.ReadAsync"/> sums for a period.</summary>
public sealed record UsageTotals(
    long TotalMicros,
    IReadOnlyList<UsageByProductDto> ByProduct,
    IReadOnlyList<UsageByMemberDto> ByMember,
    IReadOnlyList<UsageByMeterDto> ByMeter,
    IReadOnlyList<UsageDayDto> Daily);
