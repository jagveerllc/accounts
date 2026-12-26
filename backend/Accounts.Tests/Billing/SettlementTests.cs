using Accounts.Application.Commerce;
using Accounts.Domain.Commerce;
using FluentAssertions;

namespace Accounts.Tests.Billing;

public class SettlementTests
{
    private static readonly FeeSchedule Sales = new(1000, 50);
    private static readonly DateTimeOffset Deadline = DateTimeOffset.UnixEpoch.AddDays(14);

    [Theory]
    [InlineData(2000, 0, 0, 200, 1800, false)]
    [InlineData(2000, 1000, 0, 100, 900, false)]
    [InlineData(2000, 1000, 800, 100, 900, true)]
    [InlineData(2000, 2000, 0, 0, 0, false)]
    [InlineData(220, 0, 0, 50, 170, false)]
    [InlineData(505, 0, 0, 51, 454, false)]
    public void AllocateMinorUnits(long gross, long refund, long dispute, long fee, long creator, bool review)
    {
        var result = Allocation.Calculate(gross, 0, refund, dispute, Sales);
        result.Should().Be(new Allocation(fee + creator, 0, fee, creator, review));
    }

    [Fact]
    public void OneCreator_HoldThenReleaseAndReverseOnlyTheDifference()
    {
        var original = Allocation.Calculate(2000, 0, 0, 0, Sales);
        var partial = Allocation.Calculate(2000, 0, 1000, 0, Sales);
        var release = (long paid, DateTimeOffset at, bool eligible) =>
            SettlementDecision.Decide(original, paid, Deadline, at, false, eligible);
        release(0, Deadline.AddTicks(-1), true).Action.Should().Be(TransferAction.Hold);
        release(0, Deadline, false).Action.Should().Be(TransferAction.Hold);
        release(0, Deadline, true).Should().Be(new SettlementDecision(TransferAction.Transfer, 1800));
        release(1800, Deadline, true).Action.Should().Be(TransferAction.Settled);
        SettlementDecision.Decide(partial, 1800, Deadline, Deadline, false, true)
            .Should().Be(new SettlementDecision(TransferAction.Reverse, 900));
        Allocation.Calculate(500, 0, 0, 0, new FeeSchedule(0, 0)).Creator.Should().Be(500);
    }

    [Theory]
    [InlineData(1800, 2000, 2000, 1800)]
    [InlineData(1800, 2000, 2459, 2213)]
    [InlineData(1, 2, 1, 1)]
    [InlineData(1, 100, 1, 0)]
    public void TransferUsesActualBalanceMinorUnits(long share, long gross, long balance, long result) =>
        BalanceConversion.Prorate(share,gross,balance).Should().Be(result);

    [Fact]
    public void CrossBorderRequiresAnApprovedPairCurrencyAgreementAndDelay()
    {
        var route = new PayoutRoute
        {
            Approved = true, CreatorCountry = "CA", OperatorCountry = "US", Currency = "usd",
            SettlementCurrency = "cad", MaxDelayDays = 14, FullAgreement = true, Evidence = "sandbox"
        };
        var policy = new MarketplaceOptions { OperatorCountry = "US", Routes = [route] };
        policy.Permits("CA", "usd", 14).Should().BeTrue();
        policy.Permits("CA", "usd", 15).Should().BeFalse();
        policy.Permits("CA", "eur", 14).Should().BeFalse();
        policy.Permits("FR", "usd", 14).Should().BeFalse();
        policy.Routes = [route with { CreatorCountry = "ZZ" }];
        policy.Permits("ZZ", "usd", 14).Should().BeFalse();
        policy.Routes = [route with { FullAgreement = false }];
        policy.Permits("CA", "usd", 14).Should().BeFalse();
    }
}
