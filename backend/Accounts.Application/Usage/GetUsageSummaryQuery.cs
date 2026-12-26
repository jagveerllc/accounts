using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Application.Workspaces;
using Accounts.Domain.Common;
using Accounts.Domain.Usage;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Usage;

/// <summary>
/// The usage pool for the period. Amounts are USD decimal strings. <c>OnDemandUsd</c> is all usage past included
/// usage and credit; <c>OnDemandBilledUsd</c> the part billed (on-demand usage on, within <c>SpendLimitUsd</c>, which
/// is null when on-demand usage is off).
/// </summary>
/// <param name="Unlimited">Included usage has no end (no billing): what is left says nothing.</param>
/// <param name="MembersOwn">
/// A Team without a paid plan: once its credit is spent, members use their own included usage here, which is recorded in
/// their Personal workspaces.
/// </param>
public sealed record UsagePoolDto(
    string IncludedUsd,
    string IncludedUsedUsd,
    string IncludedRemainingUsd,
    string CreditUsd,
    string ReservedUsd,
    string AvailableUsd,
    string OnDemandUsd,
    string OnDemandBilledUsd,
    string? SpendLimitUsd,
    bool Unlimited,
    bool MembersOwn);

public sealed record UsageByProductDto(string Product, string Name, string Usd);

public sealed record UsageByMemberDto(string AccountId, string Name, string Email, string Usd);

public sealed record UsageRecordDto(
    string Id, DateTime At, string Product, string Meter, decimal Quantity, string Usd, string AccountId, string MemberName);

/// <param name="Scope"><c>workspace</c> for Owners and Admins; <c>self</c> when the lists only cover the caller's own usage.</param>
/// <param name="Periods">
/// Starts of the periods that can be broken down and exported (<c>GET .../usage/breakdown?period=</c>,
/// <c>GET .../usage/export?period=</c>), newest first: this one and up to 23 earlier ones with usage the caller can see.
/// </param>
/// <param name="ByMeter">This period's usage per meter (<see cref="UsageBreakdownDto.ByMeter"/>).</param>
/// <param name="Daily">This period's usage per UTC day and product (<see cref="UsageBreakdownDto.Daily"/>).</param>
public sealed record UsageSummaryDto(
    string WorkspaceId,
    DateTime PeriodStart,
    DateTime PeriodEnd,
    string Scope,
    UsagePoolDto Pool,
    string TotalUsd,
    IReadOnlyList<UsageByProductDto> ByProduct,
    IReadOnlyList<UsageByMemberDto> ByMember,
    IReadOnlyList<UsageRecordDto> Recent,
    IReadOnlyList<DateTime> Periods,
    IReadOnlyList<UsageByMeterDto> ByMeter,
    IReadOnlyList<UsageDayDto> Daily);

/// <summary>
/// Usage this period: the pool, totals by product, member, meter and day, and recent records. Every member sees the
/// pool; Owners and Admins see everyone's usage, others only their own. Totals come from the daily rollups, recent
/// records from the records themselves.
/// </summary>
public sealed record GetUsageSummaryQuery(string AccountId, string WorkspaceRef) : IRequest<UsageSummaryDto>;

public sealed class GetUsageSummaryQueryValidator : AbstractValidator<GetUsageSummaryQuery>
{
    public GetUsageSummaryQueryValidator() => RuleFor(q => q.WorkspaceRef).NotEmpty().MaximumLength(64);
}

public sealed class GetUsageSummaryQueryHandler : IRequestHandler<GetUsageSummaryQuery, UsageSummaryDto>
{
    private const int RecentCount = 25;
    private const int PeriodCount = 24;

    private readonly IAccountsDbContext _db;
    private readonly EntitlementService _entitlements;
    private readonly IUsagePeriodProvider _periods;
    private readonly ProductCatalog _catalog;
    private readonly TimeProvider _time;

    public GetUsageSummaryQueryHandler(
        IAccountsDbContext db, EntitlementService entitlements, IUsagePeriodProvider periods, ProductCatalog catalog,
        TimeProvider time)
    {
        _db = db;
        _entitlements = entitlements;
        _periods = periods;
        _catalog = catalog;
        _time = time;
    }

    public async Task<UsageSummaryDto> Handle(GetUsageSummaryQuery request, CancellationToken cancellationToken)
    {
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        var everyone = workspace.RequireMember(request.AccountId).Role.CanManageMembers();
        var now = _time.GetUtcNow().UtcDateTime;
        var period = await _periods.GetPeriodAsync(workspace.Id, now, cancellationToken);
        var entitlements = await _entitlements.ForAsync(workspace, cancellationToken);

        var ledger = await _db.Ledgers.AsNoTracking().FirstOrDefaultAsync(l => l.WorkspaceId == workspace.Id, cancellationToken);
        var current = ledger is not null && ledger.PeriodStart >= period.Start;
        // The grant as the next ledger operation will set it (prorated increases, unpaid periods).
        var included = (current ? ledger! : WorkspaceLedger.Create(workspace.Id, period.Start))
            .ProjectGrant(entitlements.Included, period.Start, period.End, now).EffectiveMicros;
        var includedUsed = current ? ledger!.IncludedUsedMicros : 0;
        var credit = ledger?.CreditMicros ?? 0;
        var reserved = ledger?.ReservedMicros ?? 0;
        var onDemand = current ? ledger!.OnDemandUsedMicros : 0;
        var onDemandBilled = current ? ledger!.OnDemandBilledMicros : 0;
        var remaining = Math.Max(0, included - includedUsed);
        var headroom = entitlements.SpendLimitMicros is { } limit ? Math.Max(0, limit - onDemandBilled) : 0;
        var available = Math.Max(0, remaining + credit - reserved + headroom);

        var mine = everyone ? null : request.AccountId;
        var totals = await UsageRollups.ReadAsync(_db, _catalog, workspace.Id, mine, period.Start, cancellationToken);
        var earlier = await UsageRollups.EarlierPeriodsAsync(
            _db, workspace.Id, mine, period.Start, PeriodCount - 1, cancellationToken);

        var records = _db.UsageRecords.AsNoTracking().Where(r => r.WorkspaceId == workspace.Id && r.PeriodStart == period.Start);
        if (mine is not null)
            records = records.Where(r => r.AccountId == mine);
        var recent = await records.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .Take(RecentCount).ToListAsync(cancellationToken);
        var recentIds = recent.Select(r => r.AccountId).Distinct().ToList();
        var names = await _db.Accounts.AsNoTracking().Where(a => recentIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => a.Name, cancellationToken);

        return new UsageSummaryDto(
            workspace.Id,
            period.Start,
            period.End,
            everyone ? "workspace" : "self",
            new UsagePoolDto(
                Money.FormatUsd(included), Money.FormatUsd(includedUsed), Money.FormatUsd(remaining),
                Money.FormatUsd(credit), Money.FormatUsd(reserved), Money.FormatUsd(available), Money.FormatUsd(onDemand),
                Money.FormatUsd(onDemandBilled),
                entitlements.SpendLimitMicros is { } spendLimit ? Money.FormatUsd(spendLimit) : null,
                entitlements.UsageUnlimited,
                OwnUsage.Applies(workspace.Kind, entitlements)),
            Money.FormatUsd(totals.TotalMicros),
            totals.ByProduct,
            totals.ByMember,
            recent.Select(r => new UsageRecordDto(r.Id, r.CreatedAt, r.Product, r.Meter, r.Quantity,
                    Money.FormatUsd(r.AmountMicros), r.AccountId, names.GetValueOrDefault(r.AccountId) ?? ""))
                .ToList(),
            [period.Start, .. earlier],
            totals.ByMeter,
            totals.Daily);
    }
}
