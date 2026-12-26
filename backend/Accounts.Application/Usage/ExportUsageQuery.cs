using System.Globalization;
using System.Runtime.CompilerServices;
using Accounts.Application.Abstractions;
using Accounts.Application.Workspaces;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Formats;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Usage;

/// <summary>A usage export: the file name and its CSV lines with their line ends, header first, read from the database as they are written.</summary>
public sealed record UsageExport(string FileName, IAsyncEnumerable<string> Lines);

/// <summary>
/// Every usage record of one period as CSV: the current period, or the one starting at <paramref name="Period"/> (a
/// period start as the usage summary's <c>periods</c> lists it). Owners and Admins get everyone's records, others
/// only their own, as on the usage page.
/// </summary>
public sealed record ExportUsageQuery(string AccountId, string WorkspaceRef, string? Period) : IRequest<UsageExport>;

public sealed class ExportUsageQueryValidator : AbstractValidator<ExportUsageQuery>
{
    public ExportUsageQueryValidator()
    {
        RuleFor(q => q.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(q => q.Period).Must(p => p is null || UsageExportFormat.TryParsePeriod(p, out _))
            .WithMessage("period must be a UTC date and time, as the usage summary's periods list them.");
    }
}

public sealed class ExportUsageQueryHandler : IRequestHandler<ExportUsageQuery, UsageExport>
{
    private readonly IAccountsDbContext _db;
    private readonly IUsagePeriodProvider _periods;
    private readonly TimeProvider _time;

    public ExportUsageQueryHandler(IAccountsDbContext db, IUsagePeriodProvider periods, TimeProvider time)
    {
        _db = db;
        _periods = periods;
        _time = time;
    }

    public async Task<UsageExport> Handle(ExportUsageQuery request, CancellationToken cancellationToken)
    {
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        var everyone = workspace.RequireMember(request.AccountId).Role.CanManageMembers();
        DateTime periodStart;
        if (request.Period is { } period && UsageExportFormat.TryParsePeriod(period, out var parsed))
            periodStart = parsed;
        else
            periodStart = (await _periods.GetPeriodAsync(workspace.Id, _time.GetUtcNow().UtcDateTime, cancellationToken)).Start;

        var records = _db.UsageRecords.AsNoTracking()
            .Where(r => r.WorkspaceId == workspace.Id && r.PeriodStart == periodStart);
        if (!everyone)
            records = records.Where(r => r.AccountId == request.AccountId);

        var accountIds = await records.Select(r => r.AccountId).Distinct().ToListAsync(cancellationToken);
        var people = await _db.Accounts.AsNoTracking().Where(a => accountIds.Contains(a.Id))
            .Select(a => new { a.Id, a.Name, a.Email })
            .ToDictionaryAsync(a => a.Id, a => (a.Name, a.Email), cancellationToken);

        var name = workspace.IsPersonal ? "personal" : workspace.Slug;
        var fileName = $"usage-{name}-{periodStart:yyyy-MM-dd}.csv";
        return new UsageExport(fileName, Lines(records, people, cancellationToken));
    }

    private static async IAsyncEnumerable<string> Lines(
        IQueryable<Domain.Usage.UsageRecord> records, IReadOnlyDictionary<string, (string Name, string Email)> people,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return UsageExportFormat.Header;
        await foreach (var record in records.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).AsAsyncEnumerable()
                           .WithCancellation(cancellationToken))
        {
            var (memberName, memberEmail) = people.GetValueOrDefault(record.AccountId, ("", ""));
            yield return Csv.Line(
                record.Id, record.CreatedAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                record.Product, record.Meter, record.Quantity.ToString("0.#########", CultureInfo.InvariantCulture),
                Money.FormatUsd(record.AmountMicros), Money.FormatUsd(record.IncludedMicros),
                Money.FormatUsd(record.CreditMicros), Money.FormatUsd(record.OnDemandMicros),
                Money.FormatUsd(record.OnDemandBilledMicros), record.AccountId, memberName, memberEmail,
                record.ReservationId ?? "");
        }
    }
}

/// <summary>The export's columns and its period parameter.</summary>
public static class UsageExportFormat
{
    public static readonly string Header = Csv.Line("id", "created_at", "product", "meter", "quantity", "amount_usd", "included_usd",
        "credit_usd", "on_demand_usd", "on_demand_billed_usd", "member_id", "member_name", "member_email", "reservation_id");

    public static bool TryParsePeriod(string value, out DateTime periodStart) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out periodStart);
}
