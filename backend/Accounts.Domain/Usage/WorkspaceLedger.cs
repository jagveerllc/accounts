using Accounts.Domain.Common;

namespace Accounts.Domain.Usage;

/// <summary>
/// How a charge was paid for, in the order of saas-design.md 12.5: included usage, then credit, then on-demand.
/// <see cref="OnDemandBilledMicros"/> is the part of <see cref="OnDemandMicros"/> that is billed (on-demand usage
/// turned on, within the spend limit); the rest is usage past the pool that isn't billed.
/// </summary>
public readonly record struct UsageCharge(
    long AmountMicros, long IncludedMicros, long CreditMicros, long OnDemandMicros, long OnDemandBilledMicros = 0);

/// <summary>
/// The included usage a workspace's plan entitles it to per period.
/// </summary>
/// <param name="FullPeriodMicros">What the plan includes for a whole paid period.</param>
/// <param name="UnpaidMicros">What stays usable while the period's invoice is unpaid (Free's Personal allowance, or 0).</param>
/// <param name="PeriodUnpaid">
/// The current period's invoice failed and isn't paid (past due or unpaid in Stripe, and not paid through this
/// period): the grant is capped at what was used when that became known, until the payment arrives.
/// </param>
public readonly record struct IncludedUsage(long FullPeriodMicros, long UnpaidMicros = 0, bool PeriodUnpaid = false)
{
    public static IncludedUsage Fixed(long micros) => new(micros, micros);
}

/// <summary>
/// A workspace's balances, one row per workspace. All amounts are micro-dollars.
/// <list type="bullet">
/// <item><see cref="IncludedGrantedMicros"/>: included usage granted for the period that starts at
/// <see cref="PeriodStart"/>. The plan's whole amount at the period start; an increase during the period adds the
/// difference prorated by the time left (as Stripe prorates its price), and a decrease takes nothing back, so
/// raising and lowering a plan can't create usage. It resets each period (no rollover).</item>
/// <item><see cref="IncludedCapMicros"/>: while the period's invoice is unpaid, the grant is capped at what was used
/// when the failure became known (Stripe renews first and charges about an hour later); the payment lifts the cap,
/// restoring the whole grant.</item>
/// <item><see cref="IncludedUsedMicros"/>: included usage spent this period. A period that ends early (an interval
/// switch moves Stripe's billing anchor) carries its overuse into the next one: what was used beyond the elapsed share
/// of its grant, so Stripe's credit for the unused time can't be combined with a fresh grant.</item>
/// <item><see cref="CreditMicros"/>: prepaid credit. It carries over between periods, and goes negative when a paid
/// credit pack is refunded or disputed after it was spent.</item>
/// <item><see cref="ReservedMicros"/>: held by active reservations.</item>
/// </list>
/// <see cref="Version"/> is the concurrency token: concurrent reservations can't both spend the same balance.
/// </summary>
public sealed class WorkspaceLedger
{
    private WorkspaceLedger()
    {
    }

    public string WorkspaceId { get; private set; } = string.Empty;

    public DateTime PeriodStart { get; private set; }

    public long IncludedUsedMicros { get; private set; }

    /// <summary>Included usage granted this period (see the class remarks).</summary>
    public long IncludedGrantedMicros { get; private set; }

    /// <summary>The highest full-period included usage granted against this period; increases are measured from it.</summary>
    public long IncludedPlanMicros { get; private set; }

    /// <summary>The grant was set for this period.</summary>
    public bool IncludedGrantSet { get; private set; }

    /// <summary>The cap on the grant while the period's invoice is unpaid, or null.</summary>
    public long? IncludedCapMicros { get; private set; }

    /// <summary>The end of the period the grant was set for (to measure an early end).</summary>
    public DateTime? PeriodEnd { get; private set; }

    public long CreditMicros { get; private set; }

    public long ReservedMicros { get; private set; }

    /// <summary>On-demand usage in this period (charged beyond included usage and credit).</summary>
    public long OnDemandUsedMicros { get; private set; }

    /// <summary>The part of <see cref="OnDemandUsedMicros"/> that is billed: on-demand usage on, within the spend limit.</summary>
    public long OnDemandBilledMicros { get; private set; }

    public uint Version { get; private set; }

    /// <param name="includedUsedMicros">Included usage of the period that is already spent (<see cref="DeletedAccountUsage"/>).</param>
    public static WorkspaceLedger Create(string workspaceId, DateTime periodStart, long includedUsedMicros = 0) =>
        new() { WorkspaceId = workspaceId, PeriodStart = periodStart, IncludedUsedMicros = includedUsedMicros };

    /// <summary>
    /// Starts a new period when <paramref name="periodStart"/> is later than the current one. A period that ends
    /// before its own end carries its overuse into the new one (see the class remarks).
    /// </summary>
    public void RollTo(DateTime periodStart)
    {
        if (periodStart <= PeriodStart)
            return;
        var carry = OveruseAt(periodStart);
        PeriodStart = periodStart;
        PeriodEnd = null;
        IncludedUsedMicros = carry;
        IncludedGrantedMicros = 0;
        IncludedPlanMicros = 0;
        IncludedGrantSet = false;
        IncludedCapMicros = null;
        OnDemandUsedMicros = 0;
        OnDemandBilledMicros = 0;
        Version++;
    }

    /// <summary>
    /// What was used beyond the share of the grant for the time until <paramref name="newStart"/>, when the period ends
    /// there before its own end; otherwise 0.
    /// </summary>
    public long OveruseAt(DateTime newStart)
    {
        if (!IncludedGrantSet || PeriodEnd is not { } end || newStart >= end || end <= PeriodStart)
            return 0;
        var earned = (long)((decimal)EffectiveGrantMicros * (newStart - PeriodStart).Ticks / (end - PeriodStart).Ticks);
        return Math.Max(0, IncludedUsedMicros - earned);
    }

    /// <summary>The grant as it can be spent: capped while the period is unpaid.</summary>
    public long EffectiveGrantMicros =>
        IncludedCapMicros is { } cap ? Math.Min(IncludedGrantedMicros, cap) : IncludedGrantedMicros;

    public readonly record struct Grant(long GrantedMicros, long PlanMicros, long? CapMicros)
    {
        public long EffectiveMicros => CapMicros is { } cap ? Math.Min(GrantedMicros, cap) : GrantedMicros;
    }

    /// <summary>
    /// The period's grant brought up to <paramref name="included"/> at <paramref name="now"/>, without changing the
    /// ledger:
    /// <list type="bullet">
    /// <item>first use in a period: the plan's whole amount;</item>
    /// <item>a higher plan: the difference times the share of the period left; a lower plan: nothing changes;
    /// unlimited usage starts and ends at once;</item>
    /// <item>the period is unpaid: capped at what is used by then (at least the unpaid allowance); paid: no cap, so
    /// the whole grant is back, not prorated.</item>
    /// </list>
    /// </summary>
    public Grant ProjectGrant(IncludedUsage included, DateTime periodStart, DateTime periodEnd, DateTime now)
    {
        long granted;
        long plan;
        if (!IncludedGrantSet)
        {
            granted = plan = Math.Max(0, included.FullPeriodMicros);
        }
        else
        {
            granted = IncludedGrantedMicros;
            plan = IncludedPlanMicros;
            if (included.FullPeriodMicros != plan && Math.Max(included.FullPeriodMicros, plan) >= Money.MaxChargeMicros)
            {
                // Unlimited usage isn't bought for a part of the period: it starts and ends whole.
                granted = plan = included.FullPeriodMicros;
            }
            else if (included.FullPeriodMicros > plan)
            {
                granted += Prorate(included.FullPeriodMicros - plan, periodStart, periodEnd, now);
                plan = included.FullPeriodMicros;
            }
        }
        long? cap = included.PeriodUnpaid
            ? IncludedCapMicros ?? Math.Max(IncludedUsedMicros, included.UnpaidMicros)
            : null;
        return new Grant(granted, plan, cap);
    }

    /// <summary>Stores <see cref="ProjectGrant"/>. Call it under the ledger lock before spending.</summary>
    public void ApplyGrant(IncludedUsage included, DateTime periodStart, DateTime periodEnd, DateTime now)
    {
        if (periodStart != PeriodStart || periodEnd <= periodStart)
            throw new InvalidOperationException("A grant must belong to the current ledger period.");
        var grant = ProjectGrant(included, periodStart, periodEnd, now);
        if (IncludedGrantSet && grant.GrantedMicros == IncludedGrantedMicros && grant.PlanMicros == IncludedPlanMicros &&
            grant.CapMicros == IncludedCapMicros && PeriodEnd == periodEnd)
            return;
        IncludedGrantedMicros = grant.GrantedMicros;
        IncludedPlanMicros = grant.PlanMicros;
        IncludedCapMicros = grant.CapMicros;
        PeriodEnd = periodEnd;
        IncludedGrantSet = true;
        Version++;
    }

    /// <summary><paramref name="micros"/> times the share of <c>[start, end)</c> left at <paramref name="now"/>, rounded down.</summary>
    public static long Prorate(long micros, DateTime start, DateTime end, DateTime now)
    {
        if (micros <= 0 || end <= start || now >= end)
            return 0;
        if (now <= start)
            return micros;
        return (long)((decimal)micros * (end - now).Ticks / (end - start).Ticks);
    }

    public long IncludedRemaining => Math.Max(0, EffectiveGrantMicros - IncludedUsedMicros);

    /// <summary>On-demand usage still allowed this period: the spend limit less what is billed. 0 when it's off (null).</summary>
    public long OnDemandHeadroom(long? spendLimitMicros) =>
        spendLimitMicros is { } limit ? Math.Max(0, limit - OnDemandBilledMicros) : 0;

    /// <summary>
    /// What can be spent: remaining included usage plus credit plus on-demand headroom, less active holds. Never
    /// negative. <paramref name="spendLimitMicros"/> is null when on-demand usage is off.
    /// </summary>
    public long Available(long? spendLimitMicros) =>
        Math.Max(0, IncludedRemaining + CreditMicros - ReservedMicros + OnDemandHeadroom(spendLimitMicros));

    /// <summary>What is left of the included usage alone, less active holds.</summary>
    public long AvailableIncluded => Math.Max(0, IncludedRemaining - ReservedMicros);

    public void Hold(long amountMicros)
    {
        ReservedMicros += amountMicros;
        Version++;
    }

    public void ReleaseHold(long amountMicros)
    {
        ReservedMicros = Math.Max(0, ReservedMicros - amountMicros);
        Version++;
    }

    /// <summary>
    /// Pays for usage that happened: included usage first, then credit, and whatever is left is on-demand usage.
    /// On-demand usage is recorded even when it isn't turned on, because the usage already happened; only the part
    /// within the spend limit (<paramref name="spendLimitMicros"/>, null when on-demand usage is off) is billed.
    /// </summary>
    public UsageCharge Charge(long amountMicros, long? spendLimitMicros = null)
    {
        var fromIncluded = Math.Min(amountMicros, IncludedRemaining);
        var fromCredit = Math.Min(amountMicros - fromIncluded, Math.Max(0, CreditMicros));
        var onDemand = amountMicros - fromIncluded - fromCredit;
        var billed = Math.Min(onDemand, OnDemandHeadroom(spendLimitMicros));

        IncludedUsedMicros += fromIncluded;
        CreditMicros -= fromCredit;
        OnDemandUsedMicros += onDemand;
        OnDemandBilledMicros += billed;
        Version++;
        return new UsageCharge(amountMicros, fromIncluded, fromCredit, onDemand, billed);
    }

    public void AddCredit(long amountMicros)
    {
        if (amountMicros <= 0)
            throw new ArgumentOutOfRangeException(nameof(amountMicros), "Credit must be positive.");
        CreditMicros += amountMicros;
        Version++;
    }

    /// <summary>Takes back credit (a refunded or disputed purchase). The balance may go negative, which blocks new reservations.</summary>
    public void DeductCredit(long amountMicros)
    {
        if (amountMicros <= 0)
            throw new ArgumentOutOfRangeException(nameof(amountMicros), "A deduction must be positive.");
        CreditMicros -= amountMicros;
        Version++;
    }
}
