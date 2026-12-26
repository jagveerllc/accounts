using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Application.Usage;
using Accounts.Domain.Billing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Billing;

/// <summary>Plans from the billing rows (<c>Billing:Provider=stripe</c>).</summary>
public sealed class BillingPlanSource : IWorkspacePlanSource
{
    private readonly IAccountsDbContext _db;
    private readonly ProductCatalog _catalog;
    private readonly BillingOptions _options;
    private readonly TimeProvider _time;

    public BillingPlanSource(IAccountsDbContext db, ProductCatalog catalog, IOptions<BillingOptions> options, TimeProvider time)
    {
        _db = db;
        _catalog = catalog;
        _options = options.Value;
        _time = time;
    }

    public async Task<IReadOnlyDictionary<string, WorkspacePlan>> GetPlansAsync(
        IReadOnlyCollection<string> workspaceIds, CancellationToken cancellationToken)
    {
        var ids = workspaceIds.Distinct().ToList();
        var rows = await _db.WorkspaceBillings.AsNoTracking()
            .Where(b => ids.Contains(b.WorkspaceId) && b.StripeSubscriptionId != null)
            .ToListAsync(cancellationToken);
        var now = _time.GetUtcNow().UtcDateTime;
        var plans = new Dictionary<string, WorkspacePlan>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (PlanCalculator.Compute(row, _catalog, now, _options.PastDueGracePeriod) is { } plan)
                plans[row.WorkspaceId] = plan;
        }
        return plans;
    }
}

/// <summary>
/// Usage periods aligned to the subscription's billing period (saas-design.md 12.15). Workspaces without a live subscription
/// use calendar months in UTC; after a subscription ends, the first Free period starts when it ended (Stripe's
/// <c>ended_at</c>, which is before the period end when Stripe cancels it, for example for non-payment), so the ledger
/// starts a Free period with Free's grant and a period never moves backwards. While items are retained after a decrease was applied early, usage stays in their period until
/// it ends, even when Stripe has already started a new one (an interval change resets Stripe's billing anchor).
/// </summary>
public sealed class BillingUsagePeriodProvider : IUsagePeriodProvider
{
    private readonly IAccountsDbContext _db;

    public BillingUsagePeriodProvider(IAccountsDbContext db) => _db = db;

    public async Task<UsagePeriod> GetPeriodAsync(string workspaceId, DateTime at, CancellationToken cancellationToken)
    {
        var billing = await _db.WorkspaceBillings.AsNoTracking()
            .Where(b => b.WorkspaceId == workspaceId)
            .Select(b => new
            {
                b.Status, b.StripeSubscriptionId, b.Interval, b.CurrentPeriodStart, b.CurrentPeriodEnd, b.RetainedPeriodStart,
                b.RetainedUntil, b.EndedAt
            })
            .FirstOrDefaultAsync(cancellationToken);
        var utc = DateTime.SpecifyKind(at, DateTimeKind.Utc);
        if (billing is null)
            return await CalendarMonthUsagePeriodProvider.MonthOf(utc);

        if (billing is { RetainedPeriodStart: { } keptStart, RetainedUntil: { } keptUntil } && keptStart <= utc && utc < keptUntil &&
            billing.Status.IsLive())
            return new UsagePeriod(keptStart, keptUntil);

        if (billing.StripeSubscriptionId is not null && billing.Status.IsLive() &&
            billing is { CurrentPeriodStart: { } start, CurrentPeriodEnd: { } end, Interval: { } interval } && end > start)
        {
            var aligned = Aligned(start, end, interval, utc);
            // Stripe's new period may have started before the retained one ended (its anchor moved); usage starts
            // there only when the retained period is over, so it isn't counted as ending early.
            return billing.RetainedUntil is { } retainedEnd && retainedEnd > aligned.Start && retainedEnd <= utc && retainedEnd < aligned.End
                ? aligned with { Start = retainedEnd }
                : aligned;
        }

        var month = await CalendarMonthUsagePeriodProvider.MonthOf(utc);
        var freeStart = billing.EndedAt is { } ended && (billing.CurrentPeriodEnd is not { } periodEnd || ended < periodEnd)
            ? ended
            : billing.CurrentPeriodEnd;
        return freeStart is { } lastEnd && lastEnd <= utc && lastEnd > month.Start && lastEnd < month.End
            ? new UsagePeriod(lastEnd, month.End)
            : month;
    }

    /// <summary>The subscription period containing <paramref name="at"/>, extrapolated when Stripe's renewal hasn't arrived yet.</summary>
    public static UsagePeriod Aligned(DateTime start, DateTime end, BillingInterval interval, DateTime at)
    {
        var months = interval == BillingInterval.Yearly ? 12 : 1;
        for (var i = 0; i < 1000 && at >= end; i++)
        {
            start = end;
            end = end.AddMonths(months);
        }
        for (var i = 0; i < 1000 && at < start; i++)
        {
            end = start;
            start = start.AddMonths(-months);
        }
        return new UsagePeriod(start, end);
    }
}
