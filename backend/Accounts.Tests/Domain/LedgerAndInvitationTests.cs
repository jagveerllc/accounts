using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Invitations;
using Accounts.Domain.Usage;
using Accounts.Domain.Workspaces;
using FluentAssertions;

namespace Accounts.Tests.Domain;

public class WorkspaceLedgerTests
{
    private static readonly DateTime October = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime November = October.AddMonths(1);

    private static WorkspaceLedger Ledger(long included, long credit = 0)
    {
        var ledger = WorkspaceLedger.Create("ws_x", October);
        ledger.ApplyGrant(IncludedUsage.Fixed(included), October, November, October.AddDays(3));
        if (credit > 0)
            ledger.AddCredit(credit);
        return ledger;
    }

    [Fact]
    public void AStaleGrantCannotRewindTheLedger()
    {
        var ledger = Ledger(100);
        ledger.RollTo(November);
        ledger.ApplyGrant(IncludedUsage.Fixed(200), November, November.AddMonths(1), November);
        var stale = () => ledger.ApplyGrant(IncludedUsage.Fixed(300), October, November, November);
        stale.Should().Throw<InvalidOperationException>();
        ledger.PeriodEnd.Should().Be(November.AddMonths(1));
        ledger.IncludedGrantedMicros.Should().Be(200);
    }

    [Fact]
    public void Charge_PaysWithIncludedUsage_ThenCredit_ThenOnDemand()
    {
        var ledger = Ledger(included: 1000, credit: 300);

        ledger.Charge(400).Should().Be(new UsageCharge(400, 400, 0, 0));
        ledger.Charge(800).Should().Be(new UsageCharge(800, 600, 200, 0));
        ledger.Charge(500).Should().Be(new UsageCharge(500, 0, 100, 400));

        ledger.IncludedUsedMicros.Should().Be(1000);
        ledger.CreditMicros.Should().Be(0);
        ledger.OnDemandUsedMicros.Should().Be(400);
    }

    [Fact]
    public void Available_IsIncludedRemainingPlusCreditLessHolds()
    {
        var ledger = Ledger(included: 1000, credit: 500);
        ledger.Hold(300);

        ledger.Available(spendLimitMicros: null).Should().Be(1200);
        ledger.Available(spendLimitMicros: 100).Should().Be(1300);
        ledger.ReleaseHold(300);
        Ledger(included: 0, credit: 500).Available(spendLimitMicros: null).Should().Be(500);
    }

    [Fact]
    public void OnDemandUsage_IsBilledOnlyWhenOn_AndUpToTheSpendLimit()
    {
        var ledger = Ledger(included: 100);

        ledger.Charge(300).Should().Be(new UsageCharge(300, 100, 0, 200, 0), "on-demand usage is off");
        ledger.Charge(300, spendLimitMicros: 250).Should().Be(new UsageCharge(300, 0, 0, 300, 250));
        ledger.Available(spendLimitMicros: 250).Should().Be(0, "the spend limit is used up");
        ledger.Available(spendLimitMicros: 1000).Should().Be(750);
        ledger.Charge(50, spendLimitMicros: 250).OnDemandBilledMicros.Should().Be(0);

        ledger.OnDemandUsedMicros.Should().Be(550);
        ledger.OnDemandBilledMicros.Should().Be(250);
        ledger.RollTo(November);
        ledger.OnDemandBilledMicros.Should().Be(0);
    }

    [Fact]
    public void RollTo_ResetsIncludedUsage_ButKeepsCreditAndHolds()
    {
        var ledger = Ledger(included: 1000, credit: 500);
        ledger.Hold(100);
        ledger.Charge(1500);

        ledger.RollTo(November);

        ledger.IncludedUsedMicros.Should().Be(0);
        ledger.IncludedGrantSet.Should().BeFalse("the new period's grant is set on first use");
        ledger.OnDemandUsedMicros.Should().Be(0);
        ledger.CreditMicros.Should().Be(0, "500 of credit paid for the part beyond included usage");
        ledger.ReservedMicros.Should().Be(100);

        ledger.RollTo(October); // never backwards
        ledger.PeriodStart.Should().Be(November);
    }

    [Fact]
    public void AnIncreaseMidPeriod_IsGrantedProrated_AndADecreaseTakesNothingBack()
    {
        var ledger = WorkspaceLedger.Create("ws_x", October);
        var start = October;
        var end = October.AddDays(30);
        ledger.ApplyGrant(IncludedUsage.Fixed(10_000_000), start, end, start.AddHours(1));
        ledger.IncludedGrantedMicros.Should().Be(10_000_000, "the period's whole amount at first use");

        // 990 USD more with a third of the period left: 330 USD.
        ledger.ApplyGrant(IncludedUsage.Fixed(1_000_000_000), start, end, start.AddDays(20));
        ledger.IncludedGrantedMicros.Should().Be(340_000_000);

        // Down and up again: no new usage.
        ledger.ApplyGrant(IncludedUsage.Fixed(10_000_000), start, end, start.AddDays(21));
        ledger.ApplyGrant(IncludedUsage.Fixed(1_000_000_000), start, end, start.AddDays(22));
        ledger.IncludedGrantedMicros.Should().Be(340_000_000);

        // Higher than ever: only the new difference, prorated.
        ledger.ApplyGrant(IncludedUsage.Fixed(1_300_000_000), start, end, start.AddDays(27));
        ledger.IncludedGrantedMicros.Should().Be(370_000_000);

        // 50 minutes before the end, 99 seats of 10 USD are worth about 1.15 USD.
        WorkspaceLedger.Prorate(990_000_000, start, end, end.AddMinutes(-50)).Should().BeInRange(1_140_000, 1_150_000);
    }

    [Fact]
    public void UnlimitedUsage_StartsAndEndsAtOnce()
    {
        var ledger = Ledger(included: 10_000_000);
        ledger.Charge(9_000_000);

        ledger.ApplyGrant(IncludedUsage.Fixed(Money.MaxChargeMicros), October, November, November.AddMinutes(-50));
        ledger.IncludedGrantedMicros.Should().Be(Money.MaxChargeMicros, "a share of the period would be a limit");
        ledger.Charge(50_000_000).Should().Be(new UsageCharge(50_000_000, 50_000_000, 0, 0));

        ledger.ApplyGrant(IncludedUsage.Fixed(20_000_000), October, November, November.AddMinutes(-40));
        ledger.IncludedGrantedMicros.Should().Be(20_000_000);
        ledger.Available(spendLimitMicros: null).Should().BeLessThanOrEqualTo(0);
    }

    [Fact]
    public void AnUnpaidPeriod_IsCappedAtWhatWasUsed_UntilPaid_ThenTheWholeGrantIsBack()
    {
        var ledger = WorkspaceLedger.Create("ws_x", October);
        var paid = new IncludedUsage(500_000_000, 1_000_000);

        // Stripe renews while the subscription is still active: the period's whole grant, and usage in that hour.
        ledger.ApplyGrant(paid, October, November, October.AddMinutes(1));
        ledger.Charge(10_000_000);

        // The charge fails an hour later: capped at what was used.
        ledger.ApplyGrant(paid with { PeriodUnpaid = true }, October, November, October.AddHours(1));
        ledger.IncludedCapMicros.Should().Be(10_000_000);
        ledger.IncludedRemaining.Should().Be(0);
        ledger.Charge(490_000_000).IncludedMicros.Should().Be(0, "nothing more comes out of the unpaid grant");

        // Paid ten days later: the whole grant, not prorated.
        ledger.ApplyGrant(paid, October, November, October.AddDays(10));
        ledger.IncludedCapMicros.Should().BeNull();
        ledger.IncludedRemaining.Should().Be(490_000_000);
    }

    [Fact]
    public void APeriodThatStartsUnpaid_KeepsOnlyTheUnpaidAllowance()
    {
        var ledger = WorkspaceLedger.Create("ws_x", October);

        ledger.ApplyGrant(new IncludedUsage(500_000_000, 1_000_000, PeriodUnpaid: true), October, November, October.AddDays(1));

        ledger.EffectiveGrantMicros.Should().Be(1_000_000, "Free's Personal allowance stays usable");
        ledger.IncludedGrantedMicros.Should().Be(500_000_000, "the paid grant waits for the payment");
    }

    [Fact]
    public void APeriodEndingEarly_CarriesItsOveruseIntoTheNextOne()
    {
        var ledger = WorkspaceLedger.Create("ws_x", October);
        var monthEnd = October.AddDays(30);
        ledger.ApplyGrant(IncludedUsage.Fixed(1_000_000_000), October, monthEnd, October.AddHours(1));
        ledger.Charge(1_000_000_000); // the whole month's pool on day one

        // Switched to yearly on day 3: 10% of the month elapsed, so 900 USD of use was ahead of time.
        ledger.RollTo(October.AddDays(3));
        ledger.IncludedUsedMicros.Should().Be(900_000_000);
        ledger.ApplyGrant(IncludedUsage.Fixed(12_000_000_000), October.AddDays(3), October.AddDays(3).AddYears(1), October.AddDays(3));
        ledger.IncludedRemaining.Should().Be(11_100_000_000);

        // A period that ran to its end carries nothing.
        var full = WorkspaceLedger.Create("ws_y", October);
        full.ApplyGrant(IncludedUsage.Fixed(100), October, November, October);
        full.Charge(100);
        full.RollTo(November);
        full.IncludedUsedMicros.Should().Be(0);
    }

    [Fact]
    public void DeductedCredit_CanGoNegative_AndBlocksSpending()
    {
        var ledger = Ledger(included: 100, credit: 1000);
        ledger.Charge(800);
        ledger.DeductCredit(1000);

        ledger.CreditMicros.Should().Be(-700);
        ledger.Available(spendLimitMicros: null).Should().Be(0);
    }
}

public class InvitationTests
{
    private static readonly DateTime Now = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

    private static (Invitation Invitation, Workspace Team) Invite(string email = "Bob@Example.com")
    {
        var owner = Account.Create("sub-owner", "owner@example.com", true, "Owner", "owner", Now);
        var team = Workspace.CreateTeam(owner, "Acme", "acme", Now);
        return (Invitation.Create(team, email, WorkspaceRole.Member, owner.Id, "hash", Now, TimeSpan.FromDays(7)), team);
    }

    [Fact]
    public void Accept_NeedsAVerifiedMatchingEmail_IgnoringCase()
    {
        var (invitation, _) = Invite();

        var unverified = Account.Create("sub-1", "bob@example.com", false, "Bob", null, Now);
        invitation.Invoking(i => i.Accept(unverified, Now)).Should().Throw<DomainException>().Which.Code.Should().Be("email-not-verified");

        var other = Account.Create("sub-2", "eve@example.com", true, "Eve", null, Now);
        invitation.Invoking(i => i.Accept(other, Now)).Should().Throw<DomainException>().Which.Code.Should().Be("email-mismatch");

        var bob = Account.Create("sub-3", "BOB@example.COM", true, "Bob", null, Now);
        invitation.Accept(bob, Now);
        invitation.StatusAt(Now).Should().Be(InvitationStatus.Accepted);
        invitation.Invoking(i => i.Accept(bob, Now)).Should().Throw<DomainException>().Which.Code.Should().Be("invitation-accepted");
    }

    [Fact]
    public void ExpiredAndRevokedInvitations_CannotBeAccepted()
    {
        var (invitation, _) = Invite();
        var bob = Account.Create("sub-3", "bob@example.com", true, "Bob", null, Now);

        invitation.Invoking(i => i.Accept(bob, Now.AddDays(7))).Should().Throw<DomainException>().Which.Code.Should().Be("invitation-expired");

        invitation.Revoke(Now);
        invitation.StatusAt(Now).Should().Be(InvitationStatus.Revoked);
        invitation.Invoking(i => i.Accept(bob, Now)).Should().Throw<DomainException>().Which.Code.Should().Be("invitation-revoked");
        invitation.Invoking(i => i.Revoke(Now)).Should().Throw<DomainException>().Which.Code.Should().Be("invitation-not-pending");
    }

    [Fact]
    public void Create_RejectsInvalidEmails() =>
        FluentActions.Invoking(() => Invite("not-an-email")).Should().Throw<DomainException>().Which.Code.Should().Be("invalid-email");
}
