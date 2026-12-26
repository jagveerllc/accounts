using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Domain.Common;
using Accounts.Domain.Moderation;
using Accounts.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts;
using Jagveer.Platform.Runtime.Database;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Moderation;

/// <summary>
/// A decision about something the person or their Team published. It never says who reported it, how many did, or what
/// they wrote.
/// </summary>
/// <param name="Team">The Team it belongs to, or null for the person's own.</param>
/// <param name="Reason">What the moderator wrote. Null when it was hidden because several people reported it.</param>
/// <param name="Automatic">True when no moderator has looked yet.</param>
/// <param name="AppealUntil">Set while the person can ask for another look.</param>
public sealed record ContentDecisionDto(
    long Id, string Product, string Kind, string? Url, string? Summary, string? Team, bool Hidden, string? Reason, bool Automatic,
    DateTime DecidedAt, DateTime? AppealUntil, string? AppealText, DateTime? AppealedAt);

/// <summary>"Decisions about your content", newest first: the person's own, and those of Teams where they are an Owner or Admin.</summary>
public sealed record ListContentDecisionsQuery(string AccountId, string? Cursor, int? Limit) : IRequest<ListPage<ContentDecisionDto>>;

/// <summary>Asks a moderator for another look at a decision (<see cref="ReportCase.AppealableUntil"/>).</summary>
public sealed record AppealDecisionCommand(string AccountId, long DecisionId, string Text) : IRequest;

public sealed class AppealDecisionCommandValidator : AbstractValidator<AppealDecisionCommand>
{
    public AppealDecisionCommandValidator() => RuleFor(c => c.Text).NotEmpty().MaximumLength(ReportAppeal.TextMaxLength);
}

public sealed class ContentDecisionHandlers(IAccountsDbContext db, TimeProvider time) :
    IRequestHandler<ListContentDecisionsQuery, ListPage<ContentDecisionDto>>,
    IRequestHandler<AppealDecisionCommand>
{
    private const int SummaryLength = 200;

    private static readonly ListOrder<ReportDecision> Newest = ListOrder<ReportDecision>.ByDescending(d => d.Id);

    public async Task<ListPage<ContentDecisionDto>> Handle(ListContentDecisionsQuery request, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var page = await Newest.PageAsync(Told(db, request.AccountId), request.Cursor, request.Limit, cancellationToken);
        var caseIds = page.Items.Select(d => d.CaseId).Distinct().ToList();
        var cases = await db.ReportCases.AsNoTracking().Include(c => c.Decisions).Where(c => caseIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, cancellationToken);
        var workspaceIds = cases.Values.Select(c => c.AuthorWorkspaceId).Distinct().ToList();
        var teams = await db.Workspaces.AsNoTracking().Where(w => workspaceIds.Contains(w.Id) && w.Kind == WorkspaceKind.Team)
            .ToDictionaryAsync(w => w.Id, w => w.Name, cancellationToken);
        return page.Select(row =>
        {
            var item = cases[row.CaseId];
            var decision = item.Decisions.First(d => d.Id == row.Id);
            var text = item.Text is { Length: > SummaryLength } ? item.Text[..SummaryLength] : item.Text;
            return new ContentDecisionDto(
                decision.Id, item.Product, item.Kind, item.Url, item.Title ?? text, teams.GetValueOrDefault(item.AuthorWorkspaceId),
                decision.Hidden, decision.Reason, decision.ModeratorAccountId is null, decision.DecidedAt,
                item.AppealableUntil(decision, now), decision.Appeal?.Text, decision.Appeal?.CreatedAt);
        });
    }

    public Task Handle(AppealDecisionCommand request, CancellationToken cancellationToken) => db.RetryOnConflictAsync(async _ =>
    {
        var caseId = await Told(db, request.AccountId).Where(d => d.Id == request.DecisionId).Select(d => d.CaseId)
            .FirstOrDefaultAsync(cancellationToken) ?? throw DomainException.NotFound("decision-not-found", "There is no such decision.");
        var item = await db.ReportCases.Include(c => c.Decisions).FirstAsync(c => c.Id == caseId, cancellationToken);
        item.Appeal(item.Decisions.First(d => d.Id == request.DecisionId), request.AccountId, request.Text, time.GetUtcNow().UtcDateTime);
        return await db.SaveChangesAsync(cancellationToken);
    }, cancellationToken);

    /// <summary>
    /// The decisions this person is told about. One that left a visible item visible isn't among them: nobody told the
    /// author about those reports.
    /// </summary>
    internal static IQueryable<ReportDecision> Told(IAccountsDbContext db, string accountId) =>
        from decision in db.ReportDecisions.AsNoTracking()
        join item in db.ReportCases on decision.CaseId equals item.Id
        where db.Members.Any(m => m.WorkspaceId == item.AuthorWorkspaceId && m.AccountId == accountId &&
                                  (m.Role == WorkspaceRole.Owner || m.Role == WorkspaceRole.Admin)) &&
              (decision.Hidden || db.ReportDecisions
                  .Where(d => d.CaseId == decision.CaseId && d.Id < decision.Id).OrderByDescending(d => d.Id)
                  .Select(d => d.Hidden).FirstOrDefault())
        select decision;
}
