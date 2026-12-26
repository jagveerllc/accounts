namespace Accounts.Application.Usage;

/// <summary>A usage period, <c>[Start, End)</c> in UTC.</summary>
public readonly record struct UsagePeriod(DateTime Start, DateTime End);

/// <summary>
/// Which period a moment belongs to for a workspace. Included usage resets at each period start. Calendar months
/// without billing; with billing, the subscription's billing period (<c>BillingUsagePeriodProvider</c>).
/// </summary>
public interface IUsagePeriodProvider
{
    Task<UsagePeriod> GetPeriodAsync(string workspaceId, DateTime at, CancellationToken cancellationToken);
}

/// <summary>Calendar months in UTC (billing off).</summary>
public sealed class CalendarMonthUsagePeriodProvider : IUsagePeriodProvider
{
    public Task<UsagePeriod> GetPeriodAsync(string workspaceId, DateTime at, CancellationToken cancellationToken) => MonthOf(at);

    public static Task<UsagePeriod> MonthOf(DateTime at)
    {
        var utc = at.Kind == DateTimeKind.Utc ? at : DateTime.SpecifyKind(at, DateTimeKind.Utc);
        var start = new DateTime(utc.Year, utc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        return Task.FromResult(new UsagePeriod(start, start.AddMonths(1)));
    }
}
