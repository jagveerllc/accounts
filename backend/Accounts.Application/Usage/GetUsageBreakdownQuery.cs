using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Workspaces;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;

namespace Accounts.Application.Usage;

/// <summary>
/// One period's usage, from the daily rollups: the total, by product, by member, by meter, and by UTC day (only days
/// with usage, oldest first). <c>PeriodEnd</c> bounds the period's days for a chart: the end of the current period;
/// for an earlier one, its end when the period provider still starts a period there, else a month after its start,
/// never past the current period's start, and always after its last day with usage.
/// </summary>
/// <param name="Scope"><c>workspace</c> for Owners and Admins; <c>self</c> when it only covers the caller's own usage.</param>
public sealed record UsageBreakdownDto(
    DateTime PeriodStart,
    DateTime PeriodEnd,
    string Scope,
    string TotalUsd,
    IReadOnlyList<UsageByProductDto> ByProduct,
    IReadOnlyList<UsageByMemberDto> ByMember,
    IReadOnlyList<UsageByMeterDto> ByMeter,
    IReadOnlyList<UsageDayDto> Daily);

/// <summary>
/// The usage of the current period, or of the one starting at <paramref name="Period"/> (a period start as the usage
/// summary's <c>periods</c> lists it). Owners and Admins get everyone's usage, others only their own, as on the usage
/// page.
/// </summary>
public sealed record GetUsageBreakdownQuery(string AccountId, string WorkspaceRef, string? Period) : IRequest<UsageBreakdownDto>;

public sealed class GetUsageBreakdownQueryValidator : AbstractValidator<GetUsageBreakdownQuery>
{
    public GetUsageBreakdownQueryValidator()
    {
        RuleFor(q => q.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(q => q.Period).Must(p => p is null || UsageExportFormat.TryParsePeriod(p, out _))
            .WithMessage("period must be a UTC date and time, as the usage summary's periods list them.");
    }
}

public sealed class GetUsageBreakdownQueryHandler : IRequestHandler<GetUsageBreakdownQuery, UsageBreakdownDto>
{
    private readonly IAccountsDbContext _db;
    private readonly IUsagePeriodProvider _periods;
    private readonly ProductCatalog _catalog;
    private readonly TimeProvider _time;

    public GetUsageBreakdownQueryHandler(IAccountsDbContext db, IUsagePeriodProvider periods, ProductCatalog catalog, TimeProvider time)
    {
        _db = db;
        _periods = periods;
        _catalog = catalog;
        _time = time;
    }

    public async Task<UsageBreakdownDto> Handle(GetUsageBreakdownQuery request, CancellationToken cancellationToken)
    {
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        var everyone = workspace.RequireMember(request.AccountId).Role.CanManageMembers();
        var current = await _periods.GetPeriodAsync(workspace.Id, _time.GetUtcNow().UtcDateTime, cancellationToken);
        var start = request.Period is { } period && UsageExportFormat.TryParsePeriod(period, out var parsed)
            ? DateTime.SpecifyKind(parsed, DateTimeKind.Utc)
            : current.Start;

        var totals = await UsageRollups.ReadAsync(
            _db, _catalog, workspace.Id, everyone ? null : request.AccountId, start, cancellationToken);

        DateTime end;
        if (start == current.Start)
        {
            end = current.End;
        }
        else
        {
            var then = await _periods.GetPeriodAsync(workspace.Id, start, cancellationToken);
            end = then.Start == start ? then.End : start.AddMonths(1);
            if (start < current.Start && end > current.Start)
                end = current.Start;
            if (totals.Daily.Count > 0)
            {
                var afterLast = totals.Daily[^1].Day.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
                if (afterLast > end)
                    end = afterLast;
            }
        }

        return new UsageBreakdownDto(
            start, DateTime.SpecifyKind(end, DateTimeKind.Utc), everyone ? "workspace" : "self",
            Money.FormatUsd(totals.TotalMicros), totals.ByProduct, totals.ByMember, totals.ByMeter, totals.Daily);
    }
}
