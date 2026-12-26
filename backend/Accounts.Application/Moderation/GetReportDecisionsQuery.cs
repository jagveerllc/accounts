using System.Text.Json.Serialization;
using Accounts.Application.Abstractions;
using Accounts.Domain.Moderation;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Moderation;

/// <summary>
/// What an app has to hide or show again, in commit order (<c>GET /v1/report-decisions</c>, saas-design.md 12.18): the
/// decisions about its own items, and about every person and Team as a whole (<c>profile</c>).
/// </summary>
public sealed record GetReportDecisionsQuery(string Product, long After, int Limit) : IRequest<ReportDecisionPage>
{
    public const int MaxPageSize = 100;
}

/// <param name="Sub">Of a profile that is a person's.</param>
public sealed record ReportDecisionEvent(
    long Id, string Kind, string ItemId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Sub,
    bool Hidden, DateTime DecidedAt);

public sealed record ReportDecisionPage(IReadOnlyList<ReportDecisionEvent> Events, long NextCursor);

public sealed class GetReportDecisionsQueryValidator : AbstractValidator<GetReportDecisionsQuery>
{
    public GetReportDecisionsQueryValidator()
    {
        RuleFor(q => q.After).GreaterThanOrEqualTo(0);
        RuleFor(q => q.Limit).InclusiveBetween(1, GetReportDecisionsQuery.MaxPageSize);
    }
}

public sealed class GetReportDecisionsQueryHandler(IAccountsDbContext db) : IRequestHandler<GetReportDecisionsQuery, ReportDecisionPage>
{
    public async Task<ReportDecisionPage> Handle(GetReportDecisionsQuery request, CancellationToken cancellationToken)
    {
        var events = await db.ReportDecisions.AsNoTracking()
            .Where(d => d.Id > request.After)
            .Join(db.ReportCases, d => d.CaseId, c => c.Id, (d, c) => new { Decision = d, Case = c })
            .Where(x => x.Case.Product == request.Product || x.Case.Kind == ReportCase.ProfileKind)
            .OrderBy(x => x.Decision.Id).Take(request.Limit)
            .Select(x => new ReportDecisionEvent(
                x.Decision.Id, x.Case.Kind, x.Case.ItemId,
                x.Case.Kind != ReportCase.ProfileKind ? null : db.Workspaces
                    .Where(w => w.Id == x.Case.ItemId && w.Kind == WorkspaceKind.Personal)
                    .SelectMany(w => w.Members).Join(db.Accounts, m => m.AccountId, a => a.Id, (_, a) => a.Sub)
                    .FirstOrDefault(),
                x.Decision.Hidden, x.Decision.DecidedAt))
            .ToListAsync(cancellationToken);
        return new ReportDecisionPage(events, events.Count == 0 ? request.After : events[^1].Id);
    }
}
