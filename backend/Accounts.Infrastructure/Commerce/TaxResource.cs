using System.Globalization;
using Accounts.Application.Administration;
using Accounts.Application.Catalog;
using Accounts.Application.Commerce;
using Accounts.Domain.Entitlements;
using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Commerce;

/// <summary>
/// The operator's returns and forms with their dates (<see cref="TaxTask"/>). It files nothing: Stripe or the authority does,
/// and the operator records here that it is done. The record is the review history itself.
/// </summary>
public sealed class TaxResource(AccountsDbContext db, IOptions<AdministrationOptions> administration, TimeProvider clock,
    IOptions<MarketplaceOptions> market) : ReviewedResource(db, administration, clock, Definition)
{
    public static AdminResource Definition { get; } = Define("taxes", "Tax tasks",
        "Returns and forms by due date. File sales tax with the totals of Stripe's tax report, which has the plans too, and 1099 forms under Connect in Stripe's Dashboard. Then record it here.",
        new AdminAction("done", "Record as filed", "Say what was filed for this period and where the confirmation is.",
            Fields: [new("reference", "Confirmation number", "text", true, 120)]));

    private const int DoneShown = 12;

    protected override Task<bool> IndependentAsync(string? scopeId, string actor, CancellationToken ct) => Task.FromResult(true);

    private sealed record Sales(int Payments, long Net, long Tax, long Returned);
    private sealed record Paid(int Creators, int Reportable);

    protected override async Task<List<AdminItem>> TargetsAsync(string query, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(Now);
        var done = await DoneAsync(db, ct);
        var rows = new List<(int Order, DateOnly Due, AdminItem Item)>();
        foreach (var task in market.Value.TaxTasks)
        {
            var shown = 0;
            foreach (var period in task.Periods(today))
            {
                var filed = done.GetValueOrDefault(period.Id);
                if (query.Length > 0 ? query != period.Id && query != task.Id : filed != null && ++shown > DoneShown) continue;
                var ended = period.End <= today;
                var state = filed != null ? "Filed" : !ended ? "Not over yet" : period.Due < today ? "Overdue" : "To file";
                var details = $"Due {period.Due:yyyy-MM-dd} · " + await FiguresAsync(period, ct) + (filed == null ? "" : $" · Filed: {filed}");
                rows.Add((filed != null ? 2 : ended ? 0 : 1, period.Due, Row(period.Id,
                    CatalogProposal.Digest(new { period.Id, task.Label, task.Region, period.Start, period.End, period.Due, filed }),
                    "Task", $"{task.Label}, {period.Name}", state, details, ended && filed == null ? ["done"] : []) with { ScopeId = period.Id }));
            }
        }
        // What is open first, the earliest due date on top; then what was filed, the newest on top.
        return rows.OrderBy(r => r.Order).ThenBy(r => r.Order == 2 ? -r.Due.DayNumber : r.Due.DayNumber).Take(200).Select(r => r.Item).ToList();
    }

    /// <summary>What was recorded for each period that is done.</summary>
    internal static Task<Dictionary<string, string?>> DoneAsync(AccountsDbContext db, CancellationToken ct) =>
        db.StaffDecisions.AsNoTracking().Where(d => d.Resource == "taxes" && d.Action == "done" && d.Stage == "approved")
            .GroupBy(d => d.Target).Select(g => new { g.Key, Value = g.Max(d => d.Value) }).ToDictionaryAsync(d => d.Key, d => d.Value, ct);

    private async Task<string> FiguresAsync(TaxPeriod period, CancellationToken ct)
    {
        var (from, to) = (period.Start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), period.End.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        if (period.Task.Region is { Length: > 0 } region)
        {
            var sales = await db.Database.SqlQuery<Sales>($"""
                SELECT count(*)::int AS "Payments",coalesce(sum(gross-tax),0)::bigint AS "Net",coalesce(sum(tax),0)::bigint AS "Tax",
                  coalesce(sum(refunded),0)::bigint AS "Returned"
                FROM market_payments WHERE tax_region={region} AND paid_at>={from} AND paid_at<{to}
                """).SingleAsync(ct);
            return $"Creators' sales in {region}: {sales.Payments}, {Usd(sales.Net)} before tax, {Usd(sales.Tax)} tax collected, {Usd(sales.Returned)} refunded";
        }
        // The federal threshold of form 1099-K. States can have lower ones: the provider's list decides.
        var paid = await db.Database.SqlQuery<Paid>($"""
            SELECT count(*)::int AS "Creators",(count(*) FILTER (WHERE total>2000000 AND payments>200))::int AS "Reportable"
            FROM (SELECT o.seller,sum(p.gross) AS total,count(*) AS payments FROM market_payments p JOIN market_orders o ON o.id=p.order_id
              WHERE o.terms ? 'creator' AND p.paid_at>={from} AND p.paid_at<{to} GROUP BY o.seller) creators
            """).SingleAsync(ct);
        return $"{paid.Creators} creators were paid, {paid.Reportable} of them over USD 20,000 and 200 payments. Stripe's list has the states' own limits";
    }

    private static string Usd(long cents) => "USD " + (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture);

    protected override async Task<AdminItem> VerifyAsync(string target, string action, string? value, string[] staffIds, CancellationToken ct)
    {
        if (action != "done" || string.IsNullOrWhiteSpace(value)) throw Invalid();
        return (await TargetsAsync(target, ct)).SingleOrDefault(r => r.Id == target) ?? throw Stale();
    }

    // The approved decision is the record.
    protected override Task ApplyAsync(StaffDecision request, string approver, CancellationToken ct) => Task.CompletedTask;
}
