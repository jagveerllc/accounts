using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Tests.TestSupport;
using FluentAssertions;

namespace Accounts.Tests.Domain;

public class PlanChangeTests
{
    private static readonly ProductCatalog Catalog = ExampleCatalog();

    internal static ProductCatalog ExampleCatalog()
    {
        var options = new CatalogOptions();
        Accounts.Api.Startup.CatalogFile.LoadInto(options, AccountsApiFactory.CatalogPath);
        return new ProductCatalog(options);
    }

    private static PlanShape Shape(string products, string interval = "monthly", int seats = 3) =>
        products == "all-apps"
            ? new PlanShape(true, [], BillingCatalog.ParseInterval(interval)!.Value, seats)
            : new PlanShape(false, products.Split(','), BillingCatalog.ParseInterval(interval)!.Value, seats);

    private static string? Keys(IReadOnlyList<PlanItem>? items) =>
        items is null ? null : string.Join(" ", items.OrderBy(i => i.Item, StringComparer.Ordinal).Select(i => $"{i.Item}x{i.Quantity}"));

    [Theory]
    // increases: now
    [InlineData("chaox", "monthly", 3, "chaox", "monthly", 5, "chaox_team_monthlyx5", null)]
    [InlineData("chaox", "monthly", 3, "chaox,arxtic", "monthly", 3, "arxtic_team_monthlyx3 chaox_team_monthlyx3", null)]
    [InlineData("chaox", "monthly", 3, "all-apps", "monthly", 3, "all_apps_team_monthlyx3", null)]
    [InlineData("chaox", "monthly", 3, "chaox", "yearly", 3, "chaox_team_yearlyx3", null)]
    // decreases: at renewal
    [InlineData("chaox", "monthly", 3, "chaox", "monthly", 2, null, "chaox_team_monthlyx2")]
    [InlineData("chaox,arxtic", "monthly", 3, "chaox", "monthly", 3, null, "chaox_team_monthlyx3")]
    [InlineData("all-apps", "monthly", 3, "chaox", "monthly", 3, null, "chaox_team_monthlyx3")]
    [InlineData("chaox", "yearly", 3, "chaox", "monthly", 3, null, "chaox_team_monthlyx3")]
    // nothing
    [InlineData("chaox", "monthly", 3, "chaox", "monthly", 3, null, null)]
    public void Decompose_SplitsIncreasesAndDecreases(
        string from, string fromInterval, int fromSeats, string to, string toInterval, int toSeats, string? now, string? later)
    {
        var split = PlanChanges.Decompose(Shape(from, fromInterval, fromSeats), Shape(to, toInterval, toSeats), Tiers.Team, Catalog);

        Keys(split.Immediate).Should().Be(now);
        Keys(split.Pending).Should().Be(later);
    }

    [Fact]
    public void Decompose_FindsMixedChanges()
    {
        var split = PlanChanges.Decompose(Shape("chaox", seats: 3), Shape("arxtic", seats: 3), Tiers.Team, Catalog);

        split.Immediate.Should().NotBeNull();
        split.Pending.Should().NotBeNull("adding Arxtic is now, dropping Chaox is at renewal: the API refuses it");
    }

    [Fact]
    public void Pro_HasOneSeat_AndProItemsAreFlat()
    {
        var items = Shape("chaox,arxtic", seats: 7).ToItems(Tiers.Pro, Catalog);

        items.Should().OnlyContain(i => i.Quantity == 1);
        PlanCalculator.FromItems(items, Catalog)!.IncludedUsageMicros.Should().Be(20 * Money.MicrosPerUsd);
        PlanCalculator.FromItems(items, Catalog)!.Seats.Should().BeNull();
    }

    [Theory]
    [InlineData("caxadia", Tiers.Pro, "monthly", 10)]
    [InlineData("caxadia", Tiers.Pro, "yearly", 120)]
    [InlineData("caxadia", Tiers.Team, "monthly", 30)]
    [InlineData("caxadia", Tiers.Team, "yearly", 360)]
    [InlineData("all-apps", Tiers.Team, "monthly", 75)]
    [InlineData("all-apps", Tiers.Pro, "yearly", 300)]
    public void Chat_UsesThePlanGrant_WithoutStackingCaxadiaOnAllApps(string products, string tier, string interval, int expectedUsd)
    {
        var items = Shape(products, interval, seats: 3).ToItems(tier, Catalog);
        PlanCalculator.FromItems(items, Catalog)!.IncludedUsageMicros.Should().Be(expectedUsd * Money.MicrosPerUsd);
    }

    [Fact]
    public void ToItems_RefusesWhatTheCatalogDoesntSell() =>
        FluentActions.Invoking(() => Shape("chaox").ToItems(Tiers.Enterprise, Catalog))
            .Should().Throw<DomainException>().Which.Code.Should().Be("invalid-plan");
}

public class PlanCalculatorTests
{
    private static readonly ProductCatalog Catalog = PlanChangeTests.ExampleCatalog();
    private static readonly DateTime Now = new(2026, 11, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Grace = TimeSpan.FromDays(7);

    private static WorkspaceBilling Billing(SubscriptionStatus status, params PlanItem[] items) => Billing(status, null, items);

    private static WorkspaceBilling Billing(SubscriptionStatus status, string? onDemandItem, params PlanItem[] items)
    {
        var billing = WorkspaceBilling.Create("ws_x");
        billing.ApplySubscription(State(status, onDemandItem, items), Now, Grace);
        return billing;
    }

    private static SubscriptionState State(SubscriptionStatus status, string? onDemandItem, params PlanItem[] items) =>
        new("sub_1", "cus_1", status, BillingInterval.Monthly, items, onDemandItem, Now.AddDays(-9), Now.AddDays(21), false);

    /// <summary>
    /// <c>validUntil</c> of the workspace service API: the next scheduled change after now, or null. Products treat the
    /// entitlements as Free past it until they read them again.
    /// </summary>
    [Fact]
    public void ValidUntil_IsTheNextScheduledChange_AfterNow()
    {
        var items = new[] { new PlanItem("caxadia_team_monthly", 3) };
        Accounts.Application.WorkspaceService.WorkspaceStates.ValidUntil(null, Now).Should().BeNull("no billing row");
        Accounts.Application.WorkspaceService.WorkspaceStates.ValidUntil(Billing(SubscriptionStatus.Active, items), Now)
            .Should().BeNull("an active subscription that renews has nothing scheduled");

        var pastDue = Billing(SubscriptionStatus.PastDue, items);
        Accounts.Application.WorkspaceService.WorkspaceStates.ValidUntil(pastDue, Now).Should().Be(Now.AddDays(7), "the grace period ends");
        Accounts.Application.WorkspaceService.WorkspaceStates.ValidUntil(pastDue, Now.AddDays(7))
            .Should().BeNull("a change that is due is already in the entitlements computed now");

        var cancelling = WorkspaceBilling.Create("ws_x");
        cancelling.ApplySubscription(new SubscriptionState("sub_1", "cus_1", SubscriptionStatus.Active, BillingInterval.Monthly, items, null,
            Now.AddDays(-9), Now.AddDays(21), CancelAtPeriodEnd: true), Now, Grace);
        Accounts.Application.WorkspaceService.WorkspaceStates.ValidUntil(cancelling, Now).Should().Be(Now.AddDays(21), "it ends with its paid period");
        cancelling.NextEntitlementChangeAt.Should().Be(Now.AddDays(21), "the same moment the worker refreshes the claims");
        Accounts.Application.WorkspaceService.WorkspaceStates.ValidUntil(cancelling, Now.AddDays(21))
            .Should().BeNull("once it has ended, nothing else is scheduled");

        var decreasing = Billing(SubscriptionStatus.Active, items);
        decreasing.SetPending([new PlanItem("caxadia_team_monthly", 2)], "acc_x", Now);
        Accounts.Application.WorkspaceService.WorkspaceStates.ValidUntil(decreasing, Now).Should().Be(Now.AddDays(21), "the decrease takes effect at renewal");
        decreasing.Retain(items, Now.AddDays(-9), Now.AddDays(2), Now, Grace);
        Accounts.Application.WorkspaceService.WorkspaceStates.ValidUntil(decreasing, Now).Should().Be(Now.AddDays(2), "the earliest one");

        var ended = WorkspaceBilling.Create("ws_x");
        ended.ApplySubscription(new SubscriptionState("sub_1", "cus_1", SubscriptionStatus.Canceled, BillingInterval.Monthly, items, null,
            Now.AddDays(-9), Now.AddDays(21), CancelAtPeriodEnd: true), Now, Grace);
        Accounts.Application.WorkspaceService.WorkspaceStates.ValidUntil(ended, Now).Should().BeNull("an ended subscription is already Free");
    }

    [Theory]
    [InlineData(SubscriptionStatus.Active, true)]
    [InlineData(SubscriptionStatus.Trialing, true)]
    [InlineData(SubscriptionStatus.PastDue, true)]
    [InlineData(SubscriptionStatus.Unpaid, true)]
    [InlineData(SubscriptionStatus.Canceled, false)]
    [InlineData(SubscriptionStatus.Incomplete, false)]
    [InlineData(SubscriptionStatus.Paused, false)]
    public void OnlyActiveTrialingAndGraceAreEntitled(SubscriptionStatus status, bool hasPlan)
    {
        var plan = PlanCalculator.Compute(Billing(status, new PlanItem("chaox_team_monthly", 3)), Catalog, Now, Grace);
        (plan is { ProductTiers.Count: > 0 }).Should().Be(hasPlan);
        if (status == SubscriptionStatus.Unpaid)
            plan!.Suspended.Should().BeTrue("unpaid keeps a suspended plan: Free's features, the paid grant for later");
    }

    [Fact]
    public void AnEndedSubscription_StartsFreeWhenItEnded_AndKeepsAnUnpaidPeriodCapped()
    {
        var items = new[] { new PlanItem("chaox_team_monthly", 3) };
        var billing = WorkspaceBilling.Create("ws_x");
        billing.ApplySubscription(new SubscriptionState("sub_1", "cus_1", SubscriptionStatus.Canceled, BillingInterval.Monthly, items, null,
            Now.AddDays(-9), Now.AddDays(21), false, EndedAt: Now.AddHours(-1)), Now, Grace);

        billing.FreeStartsAt.Should().Be(Now.AddHours(-1), "Stripe ended it before the period end");
        var plan = PlanCalculator.Compute(billing, Catalog, Now, Grace);
        plan!.ProductTiers.Should().BeEmpty("Free");
        plan.PeriodUnpaid.Should().BeTrue("the period it ended in was never paid");
        PlanCalculator.Compute(billing, Catalog, Now.AddDays(21), Grace).Should().BeNull("that period is over");

        billing.MarkPaidThrough(Now.AddDays(21));
        PlanCalculator.Compute(billing, Catalog, Now, Grace).Should().BeNull("a paid period that ended early is plain Free");

        // Without ended_at, the moment the row first saw it ended.
        var other = WorkspaceBilling.Create("ws_y");
        other.ApplySubscription(new SubscriptionState("sub_2", "cus_2", SubscriptionStatus.Canceled, BillingInterval.Monthly, items, null,
            Now.AddDays(-9), Now.AddDays(21), false), Now, Grace);
        other.FreeStartsAt.Should().Be(Now);
        other.ApplySubscription(new SubscriptionState("sub_2", "cus_2", SubscriptionStatus.Canceled, BillingInterval.Monthly, items, null,
            Now.AddDays(-9), Now.AddDays(21), false), Now.AddHours(3), Grace);
        other.FreeStartsAt.Should().Be(Now, "a later read doesn't move it");
    }

    /// <summary>A subscription set to cancel at its period end (in 21 days), as last read from Stripe at <paramref name="at"/>.</summary>
    private static WorkspaceBilling Cancelling(SubscriptionStatus status, DateTime at)
    {
        var billing = WorkspaceBilling.Create("ws_x");
        billing.ApplySubscription(new SubscriptionState("sub_1", "cus_1", status, BillingInterval.Monthly,
            [new PlanItem("caxadia_team_monthly", 3)], null, Now.AddDays(-9), Now.AddDays(21), CancelAtPeriodEnd: true), at, Grace);
        return billing;
    }

    /// <summary>
    /// A subscription set to cancel ends at its period end, not when Stripe's <c>customer.subscription.deleted</c>
    /// arrives (Stripe retries it for about three days). Stripe still says active (or trialing, or past due) until then.
    /// </summary>
    [Theory]
    [InlineData(SubscriptionStatus.Active)]
    [InlineData(SubscriptionStatus.Trialing)]
    [InlineData(SubscriptionStatus.PastDue)]
    public void ACancellingSubscription_EndsAtItsPeriodEnd_WithoutWaitingForStripe(SubscriptionStatus status)
    {
        var end = Now.AddDays(21);
        var billing = Cancelling(status, end.AddDays(-1));

        billing.CancelsAt.Should().Be(end);
        billing.NextEntitlementChangeAt.Should().Be(end);
        PlanCalculator.IsEntitled(billing, end.AddSeconds(-1), Grace).Should().BeTrue();
        PlanCalculator.Compute(billing, Catalog, end.AddSeconds(-1), Grace)!.ProductTiers["caxadia"].Should().Be("team");

        PlanCalculator.IsEntitled(billing, end, Grace).Should().BeFalse("the paid period is over");
        PlanCalculator.Compute(billing, Catalog, end, Grace).Should().BeNull("Free, and no suspended plan keeps a grant for after the end");
        PlanCalculator.Compute(billing, Catalog, end.AddDays(3), Grace).Should().BeNull();
    }

    [Fact]
    public void ACancellingSubscription_GetsNoGracePeriod_PastItsEnd()
    {
        var end = Now.AddDays(21);

        // Past due since a day before the end: the grace period would run six days past it.
        var late = Cancelling(SubscriptionStatus.PastDue, end.AddDays(-1));
        late.GraceEndsAt(Grace).Should().Be(end.AddDays(6));
        late.NextEntitlementChangeAt.Should().Be(end, "the cancellation comes first");
        PlanCalculator.IsEntitled(late, end, Grace).Should().BeFalse("a deliberate cancellation isn't extended by the grace period");
        late.UpdateNextEntitlementChange(end, Grace);
        late.NextEntitlementChangeAt.Should().BeNull("the grace period's end changes nothing once the plan has ended");

        // Past due since the start: the grace period ends first, as without a cancellation.
        var early = Cancelling(SubscriptionStatus.PastDue, Now);
        early.NextEntitlementChangeAt.Should().Be(Now.AddDays(7));
        PlanCalculator.IsEntitled(early, Now.AddDays(7), Grace).Should().BeFalse();
        early.UpdateNextEntitlementChange(Now.AddDays(7), Grace);
        early.NextEntitlementChangeAt.Should().Be(end, "then the cancellation");
    }

    [Fact]
    public void ANonCancellingSubscription_StaysEntitledPastItsPeriodEnd_UntilStripeRenewsIt()
    {
        var billing = Billing(SubscriptionStatus.Active, new PlanItem("caxadia_team_monthly", 3));

        billing.CancelsAt.Should().BeNull();
        billing.NextEntitlementChangeAt.Should().BeNull();
        PlanCalculator.IsEntitled(billing, Now.AddDays(24), Grace).Should().BeTrue("a late renewal webhook doesn't cut off a paying customer");
        PlanCalculator.Compute(billing, Catalog, Now.AddDays(24), Grace)!.ProductTiers["caxadia"].Should().Be("team");

        // Resumed before the end: the same.
        var resumed = Cancelling(SubscriptionStatus.Active, Now);
        resumed.ApplySubscription(new SubscriptionState("sub_1", "cus_1", SubscriptionStatus.Active, BillingInterval.Monthly,
            [new PlanItem("caxadia_team_monthly", 3)], null, Now.AddDays(-9), Now.AddDays(21), false), Now.AddDays(1), Grace);
        resumed.NextEntitlementChangeAt.Should().BeNull();
        PlanCalculator.IsEntitled(resumed, Now.AddDays(24), Grace).Should().BeTrue();

        // Stripe's flag stays on an ended subscription, which is already Free: nothing is scheduled.
        var ended = WorkspaceBilling.Create("ws_z");
        ended.ApplySubscription(new SubscriptionState("sub_3", "cus_3", SubscriptionStatus.Canceled, BillingInterval.Monthly,
            [new PlanItem("caxadia_team_monthly", 3)], null, Now.AddDays(-9), Now.AddDays(21), CancelAtPeriodEnd: true), Now, Grace);
        ended.CancelsAt.Should().BeNull();
        ended.NextEntitlementChangeAt.Should().BeNull();
    }

    [Fact]
    public void PastDue_EndsAfterTheGracePeriod()
    {
        var billing = Billing(SubscriptionStatus.PastDue, new PlanItem("chaox_team_monthly", 3));

        PlanCalculator.Compute(billing, Catalog, Now.AddDays(7).AddSeconds(-1), Grace)!.Suspended.Should().BeFalse();
        PlanCalculator.Compute(billing, Catalog, Now.AddDays(7), Grace)!.Suspended.Should().BeTrue();
        billing.NextEntitlementChangeAt.Should().Be(Now.AddDays(7));
    }

    [Fact]
    public void RetainedItems_KeepTheHigherPlanUntilTheyExpire()
    {
        var billing = Billing(SubscriptionStatus.Active, new PlanItem("chaox_team_monthly", 2));
        billing.Retain([new PlanItem("all_apps_team_monthly", 5)], Now.AddDays(-30), Now.AddDays(1), Now, Grace);

        var kept = PlanCalculator.Compute(billing, Catalog, Now, Grace)!;
        kept.Seats.Should().Be(2, "seats are always what Stripe bills now");
        kept.ProductTiers.Keys.Should().BeEquivalentTo(["arxtic", "ayrport", "biostox", "caxadia", "chaox", "xygnal"]);
        kept.IncludedUsageMicros.Should().Be(125 * Money.MicrosPerUsd);
        billing.NextEntitlementChangeAt.Should().Be(Now.AddDays(1));

        var after = PlanCalculator.Compute(billing, Catalog, Now.AddDays(1), Grace)!;
        after.Seats.Should().Be(2);
        after.ProductTiers.Keys.Should().Equal("chaox");
    }

    [Theory]
    [InlineData(SubscriptionStatus.PastDue)]
    [InlineData(SubscriptionStatus.Unpaid)]
    public void RenewalFailureKeepsPaidYearUntilTheRetainedBoundary(SubscriptionStatus status)
    {
        var billing = Billing(status, new PlanItem("chaox_team_monthly", 3));
        var until = Now.AddHours(1);
        billing.Retain([new PlanItem("chaox_team_yearly", 3)], Now.AddYears(-1), until, Now, Grace);
        PlanCalculator.Compute(billing, Catalog, Now, Grace)!.PeriodUnpaid.Should().BeTrue();
        billing.MarkPaidThrough(until);
        var plan = PlanCalculator.Compute(billing, Catalog, Now, Grace)!;
        plan.PeriodUnpaid.Should().BeFalse();
        plan.Suspended.Should().BeFalse();
        PlanCalculator.Compute(billing, Catalog, until, Grace)!.PeriodUnpaid.Should().BeTrue();
    }

    [Fact]
    public void PastDue_KeepsFeatures_CapsAnUnpaidPeriod_AndTurnsOnDemandOff()
    {
        var billing = Billing(SubscriptionStatus.PastDue, "si_metered", new PlanItem("chaox_team_monthly", 3));
        billing.SetOnDemand(true, 5_000_000);

        var plan = PlanCalculator.Compute(billing, Catalog, Now, Grace)!;
        plan.ProductTiers["chaox"].Should().Be("team");
        plan.PeriodUnpaid.Should().BeTrue("no paid invoice covers the current period");
        plan.SpendLimitMicros.Should().BeNull();
        plan.Suspended.Should().BeFalse();

        // A paid invoice for this period (an older one is what's past due): no cap.
        billing.MarkPaidThrough(billing.CurrentPeriodEnd!.Value);
        PlanCalculator.Compute(billing, Catalog, Now, Grace)!.PeriodUnpaid.Should().BeFalse();

        // After the grace period: suspended (Free's features), the paid grant kept for when it's paid.
        var suspended = PlanCalculator.Compute(Billing(SubscriptionStatus.PastDue, new PlanItem("chaox_team_monthly", 3)), Catalog,
            Now.AddDays(8), Grace)!;
        suspended.Suspended.Should().BeTrue();
        var entitlements = Accounts.Application.Entitlements.EntitlementCalculator.Compute(Catalog,
            Accounts.Domain.Workspaces.WorkspaceKind.Team, 3, suspended);
        entitlements.UsageTier.Should().Be("free");
        entitlements.Included.FullPeriodMicros.Should().Be(30_000_000);
        entitlements.Included.PeriodUnpaid.Should().BeTrue();
    }

    [Fact]
    public void TheSpendLimitApplies_OnlyWhenOnDemandIsOn()
    {
        var billing = Billing(SubscriptionStatus.Active, "si_metered", new PlanItem("chaox_pro_monthly", 1));
        PlanCalculator.Compute(billing, Catalog, Now, Grace)!.SpendLimitMicros.Should().BeNull();

        billing.SetOnDemand(true, 5_000_000);
        PlanCalculator.Compute(billing, Catalog, Now, Grace)!.SpendLimitMicros.Should().Be(5_000_000);
        FluentActions.Invoking(() => billing.SetOnDemand(true, WorkspaceBilling.MaxSpendLimitMicros + 1))
            .Should().Throw<DomainException>().Which.Code.Should().Be("invalid-spend-limit");
    }

    /// <summary>Stripe bills on-demand usage through the metered item alone, so it is never on without one.</summary>
    [Theory]
    [InlineData("sub_1", SubscriptionStatus.Canceled)] // the plan ended
    [InlineData("sub_1", SubscriptionStatus.Active)] // someone removed the metered price in the Stripe Dashboard
    [InlineData("sub_2", SubscriptionStatus.Active)] // a new subscription after the old one ended
    public void OnDemand_GoesOff_WithTheMeteredItem_AndKeepsItsLimit(string subscription, SubscriptionStatus status)
    {
        var plan = new PlanItem("chaox_pro_monthly", 1);
        var billing = Billing(SubscriptionStatus.Active, "si_metered", plan);
        billing.SetOnDemand(true, 5_000_000);
        if (subscription != "sub_1")
            billing.ApplySubscription(State(SubscriptionStatus.Canceled, "si_metered", plan), Now, Grace);

        billing.ApplySubscription(State(status, null, plan) with { SubscriptionId = subscription }, Now, Grace);

        billing.OnDemandEnabled.Should().BeFalse();
        billing.SpendLimitMicros.Should().Be(5_000_000);
        FluentActions.Invoking(() => billing.SetOnDemand(true, 5_000_000)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ANewSubscription_StartsClean_AndAnEndedOneDropsPendingChanges()
    {
        var billing = Billing(SubscriptionStatus.Active, new PlanItem("chaox_team_monthly", 3));
        billing.SetPending([new PlanItem("chaox_team_monthly", 2)], "acc_x", Now);
        billing.MarkPaidThrough(Now.AddYears(2));

        billing.ApplySubscription(new SubscriptionState("sub_1", "cus_1", SubscriptionStatus.Canceled, BillingInterval.Monthly,
            [new PlanItem("chaox_team_monthly", 3)], null, Now, Now.AddDays(30), false), Now, Grace);
        billing.PendingItems.Should().BeNull();
        billing.HasLiveSubscription.Should().BeFalse();

        var next = new SubscriptionState("sub_2", "cus_1", SubscriptionStatus.Active, BillingInterval.Yearly,
            [new PlanItem("all_apps_team_yearly", 3)], null, Now, Now.AddYears(1), false);
        billing.IsDuplicate(next).Should().BeFalse();
        billing.ApplySubscription(next, Now, Grace);
        billing.StripeSubscriptionId.Should().Be("sub_2");
        billing.PaidThrough.Should().BeNull("what the old subscription paid for says nothing about the new one");
        billing.IsDuplicate(next with { SubscriptionId = "sub_3" }).Should().BeTrue();
    }
}

public class UsagePeriodTests
{
    private static readonly DateTime Start = new(2026, 10, 15, 8, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void Aligned_FollowsTheSubscription_AndExtrapolatesBeforeStripeRenews()
    {
        var end = Start.AddMonths(1);

        BillingUsagePeriodProvider.Aligned(Start, end, BillingInterval.Monthly, Start.AddDays(3))
            .Should().Be(new Accounts.Application.Usage.UsagePeriod(Start, end));
        BillingUsagePeriodProvider.Aligned(Start, end, BillingInterval.Monthly, end.AddHours(1))
            .Should().Be(new Accounts.Application.Usage.UsagePeriod(end, end.AddMonths(1)));
        BillingUsagePeriodProvider.Aligned(Start, Start.AddYears(1), BillingInterval.Yearly, Start.AddYears(1).AddDays(2))
            .Should().Be(new Accounts.Application.Usage.UsagePeriod(Start.AddYears(1), Start.AddYears(2)));
    }
}

public class BillingCatalogTests
{
    [Fact]
    public void TheExampleCatalog_SellsEveryProductAndAllApps()
    {
        var billing = PlanChangeTests.ExampleCatalog().Billing;

        billing.Items.Should().HaveCount(28);
        billing.FindItem("all-apps", "team", BillingInterval.Yearly)!.Key.Should().Be("all_apps_team_yearly");
        billing.LookupKeys.Should().Contain(["credit_pack_50", "on_demand_usage", "on_demand_usage_yearly", "chaox_pro_monthly", "caxadia_team_yearly", "ayrport_pro_monthly", "xygnal_pro_monthly"]);
    }

    [Fact]
    public void BrokenBillingSections_AreRefused()
    {
        var options = new CatalogOptions();
        Accounts.Api.Startup.CatalogFile.LoadInto(options, AccountsApiFactory.CatalogPath);
        options.Billing!.Items["chaox_free_monthly"] = new() { Product = "chaox", Tier = "free", Interval = "monthly" };
        options.Billing.Items["nope_pro_monthly"] = new() { Product = "nope", Tier = "pro", Interval = "monthly" };
        options.Billing.Items["Chaox Pro"] = new() { Product = "chaox", Tier = "pro", Interval = "weekly" };
        options.Billing.Items["chaox_pro_monthly_2"] = new() { Product = "chaox", Tier = "pro", Interval = "monthly" };
        options.Billing.CreditPacks["credit_pack_0"] = new() { CreditUsd = 0 };
        options.Billing.OnDemand!.Prices.Remove("yearly");

        var errors = CatalogOptionsValidator.Errors(options).ToList();

        errors.Should().Contain(e => e.Contains("chaox_free_monthly: Tier must be pro or team"));
        errors.Should().Contain(e => e.Contains("nope_pro_monthly: Product must be a catalog product or all-apps"));
        errors.Should().Contain(e => e.Contains("Chaox Pro: lookup keys are lowercase"));
        errors.Should().Contain(e => e.Contains("Chaox Pro: Interval must be monthly or yearly"));
        errors.Should().Contain(e => e.Contains("another item already sells chaox pro monthly"));
        errors.Should().Contain(e => e.Contains("credit_pack_0: CreditUsd must be more than 0"));
        errors.Should().Contain(e => e.Contains("needs a yearly price"));
    }
}
