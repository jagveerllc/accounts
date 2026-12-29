using System.Text.Json.Serialization;
using Accounts.Application.Abstractions;
using Accounts.Application.Profiles;
using Microsoft.Extensions.Options;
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

public sealed class GetReportDecisionsQueryHandler(IAccountsDbContext db, IOptions<ProfileSupportOptions> support) : IRequestHandler<GetReportDecisionsQuery, ReportDecisionPage>
{
    public async Task<ReportDecisionPage> Handle(GetReportDecisionsQuery request, CancellationToken cancellationToken)
    {
        // Both writers allocate positions under the same report lock. Union in one statement so
        // a reader cannot skip one writer while advancing over an event from the other.
        // Final profile and agent releases remain available to direct consumers using an older cursor.
        // Product item decisions come exclusively from Administration after a verified cutover.
        var retired = support.Value.RetireLegacy;
        var legacy = from d in db.ReportDecisions.AsNoTracking()
                     join c in db.ReportCases on d.CaseId equals c.Id
                     where d.Id > request.After && (c.Kind == ReportCase.ProfileKind ||
                         c.Product == request.Product && (!retired || c.Kind == ReportCase.AgentKind))
                     select new
                     {
                         d.Id, c.Kind, c.ItemId,
                         Hidden = d.Hidden || (c.Kind == ReportCase.ProfileKind || c.Kind == ReportCase.AgentKind) &&
                             db.ProfileRestrictions.Any(r => r.ProfileId == c.ItemId && r.Hidden),
                         d.DecidedAt
                     };
        var projected = from r in db.ProfileRestrictions.AsNoTracking()
                        join p in db.Profiles on r.ProfileId equals p.Id
                        where r.FeedId > request.After && (p.Id == p.WorkspaceId ||
                            db.Agents.Any(a => a.Id == p.Id && a.Product == request.Product) ||
                            !db.Agents.Any(a => a.Id == p.Id) &&
                                db.ProfileReaders.Any(reader => reader.ProfileId == p.Id && reader.Product == request.Product))
                        select new
                        {
                            Id = r.FeedId,
                            Kind = p.Id == p.WorkspaceId ? ReportCase.ProfileKind : ReportCase.AgentKind,
                            ItemId = r.ProfileId,
                            Hidden = r.Hidden || db.ProfileRestrictions.Any(other => other.ProfileId == r.ProfileId && other.Hidden) ||
                                db.ReportCases.Any(c => c.ItemId == r.ProfileId && c.Hidden &&
                                    (c.Kind == ReportCase.ProfileKind || c.Kind == ReportCase.AgentKind)),
                            DecidedAt = r.ChangedAt
                        };
        // A legacy-only installation retains its contract. New support deployments expose
        // workspace identifiers by default, with subject disclosure controlled by the server.
        var includeSubject = !support.Value.Enabled || support.Value.SubjectProducts.Contains(request.Product, StringComparer.Ordinal);
        var events = await legacy.Concat(projected).OrderBy(e => e.Id).Take(request.Limit)
            .Select(e => new ReportDecisionEvent(e.Id, e.Kind, e.ItemId,
                !includeSubject || e.Kind != ReportCase.ProfileKind ? null : db.Workspaces
                    .Where(w => w.Id == e.ItemId && w.Kind == WorkspaceKind.Personal)
                    .SelectMany(w => w.Members).Join(db.Accounts, m => m.AccountId, a => a.Id, (_, a) => a.Sub)
                    .FirstOrDefault(),
                e.Hidden, e.DecidedAt))
            .ToListAsync(cancellationToken);
        return new ReportDecisionPage(events, events.Count == 0 ? request.After : events[^1].Id);
    }
}
