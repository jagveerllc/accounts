using Accounts.Domain.Usage;
using FluentAssertions;

namespace Accounts.Tests.Domain;

public class UsageDailyRollupTests
{
    private static readonly DateTime October = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

    private static UsageRecord Record(DateTime at, decimal quantity, long micros, string account = "acc_1", string meter = "chaox.ai_tokens") =>
        UsageRecord.Create("ws_1", "chaox", "chaox-service", account, meter, quantity,
            new UsageCharge(micros, micros, 0, 0), October, at, "rsv_1");

    [Fact]
    public void Add_SumsTheRecordsOfOneUtcDay()
    {
        var first = Record(October.AddDays(2).AddHours(23).AddMinutes(59), 1.5m, 3);
        var rollup = UsageDailyRollup.For(first);
        rollup.Add(first);
        rollup.Add(Record(October.AddDays(2), 2.25m, 5));

        rollup.Day.Should().Be(new DateOnly(2026, 10, 3));
        rollup.PeriodStart.Should().Be(October);
        (rollup.AmountMicros, rollup.Quantity, rollup.RecordCount).Should().Be((8L, 3.75m, 2L));
        rollup.Version.Should().Be(2u);
    }

    [Fact]
    public void Add_RefusesARecordOfAnotherDayMeterOrMember()
    {
        var record = Record(October.AddDays(2), 1, 1);
        var rollup = UsageDailyRollup.For(record);

        rollup.Covers(Record(October.AddDays(3), 1, 1)).Should().BeFalse();
        rollup.Covers(Record(October.AddDays(2), 1, 1, account: "acc_2")).Should().BeFalse();
        rollup.Covers(Record(October.AddDays(2), 1, 1, meter: "chaox.cloud_cpu_seconds")).Should().BeFalse();
        FluentActions.Invoking(() => rollup.Add(Record(October.AddDays(3), 1, 1))).Should().Throw<InvalidOperationException>();
        rollup.RecordCount.Should().Be(0);
    }

    [Fact]
    public void DayOf_IsTheUtcDay()
    {
        UsageDailyRollup.DayOf(new DateTime(2026, 10, 3, 23, 30, 0, DateTimeKind.Utc)).Should().Be(new DateOnly(2026, 10, 3));
        var local = new DateTimeOffset(2026, 10, 4, 1, 30, 0, TimeSpan.FromHours(2)).UtcDateTime.ToLocalTime();
        UsageDailyRollup.DayOf(local).Should().Be(new DateOnly(2026, 10, 3));
    }
}
