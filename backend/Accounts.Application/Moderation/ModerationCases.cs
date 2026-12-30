using System.Linq.Expressions;
using Accounts.Application.Administration;
using Microsoft.Extensions.Options;
using System.Text.Json.Serialization;
using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Domain.Common;
using Accounts.Domain.Moderation;
using Accounts.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts;
using Jagveer.Platform.Runtime.Database;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Moderation;

/// <summary>The person or Team that published an item. A person is named after their account.</summary>
public sealed record CaseAuthorDto(string WorkspaceId, string Name, WorkspaceKind Kind, string Slug);

/// <summary>A reported item in the moderators' list. <paramref name="Summary"/> is its title, or how its text starts.</summary>
/// <param name="Urgent">True while it waits and someone called it unsafe, illegal or malware, or reports hid it.</param>
/// <param name="Product">The catalog's product key, or <c>accounts</c> for a profile, which belongs to every app.</param>
public sealed record CaseSummaryDto(
    string Id, string Product, string Kind, string? Summary, CaseState State, bool Hidden, bool Urgent, int Reports, DateTime OpenedAt,
    DateTime? ClosedAt, CaseAuthorDto Author);

public sealed record CaseReportDto(
    string Id, string ReporterName, string Product, ReportCategory Category, string? Reason, DateTime CreatedAt, bool Waiting);

public sealed record CaseAppealDto(string Name, string Text, DateTime CreatedAt);

/// <param name="Moderator">Null when the item was hidden because several people reported it.</param>
public sealed record CaseDecisionDto(
    long Id, bool Hidden, string? Reason, string? Moderator, DateTime DecidedAt, CaseAppealDto? Appeal);

/// <summary>Everything a moderator needs to decide. The texts and pictures come from people: show them as text and images only.</summary>
/// <param name="Version">Which copy of the item this is. A decision names it.</param>
/// <param name="Own">True for the moderator's own content, and that of a Team they are in.</param>
/// <param name="CanDecide">False for their own while another moderator could decide (<see cref="Moderators"/>).</param>
/// <param name="AuthorHidden">True when the author is suspended.</param>
/// <param name="OtherCases">The author's other cases, newest first.</param>
public sealed record CaseDto(
    string Id, string Product, string Kind, string ItemId, string Version, string? Url, string? Title, string? Text, string? Context,
    IReadOnlyList<ReportedImage> Images, CaseState State, bool Hidden, bool Urgent, DateTime OpenedAt, DateTime? ClosedAt, bool Own, bool CanDecide,
    CaseAuthorDto Author, bool AuthorHidden, IReadOnlyList<CaseReportDto> Reports, IReadOnlyList<CaseDecisionDto> Decisions,
    IReadOnlyList<CaseSummaryDto> OtherCases)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IdentityDelegated { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AccessDelegated { get; init; }
}

/// <summary>
/// The moderators' list: cases that wait (open and appealed), the urgent ones and then the longest waiting first, or with
/// <paramref name="Closed"/> the decided ones, newest first.
/// </summary>
public sealed record ListCasesQuery(string Sub, bool Closed, string? Cursor, int? Limit) : IRequest<ListPage<CaseSummaryDto>>;

public sealed record GetCaseQuery(string Sub, string AccountId, string CaseId) : IRequest<CaseDto>;

/// <summary>
/// A moderator hides the item or shows it, with a reason the author reads. The same call answers an appeal. Nobody
/// decides about their own content or that of a Team they are in while another moderator could, and an operator's account
/// can't be hidden.
/// </summary>
/// <param name="Version">The copy the moderator looked at (<see cref="CaseDto.Version"/>). When a newer one was reported since, they look again.</param>
public sealed record DecideCaseCommand(string Sub, string AccountId, string CaseId, string? Version, bool? Hidden, string Reason) : IRequest<CaseDto>;

/// <summary>The same decision about a person or a Team as a whole: suspends them in every app, reported or not.</summary>
public sealed record DecideProfileCommand(string Sub, string AccountId, string WorkspaceId, bool? Hidden, string Reason) : IRequest<CaseDto>
{
    // Never bound from HTTP. Set only by the independent approval path in IdentityResource.
    internal Guid? ReviewId { get; init; }
}

public sealed class DecideCaseCommandValidator : AbstractValidator<DecideCaseCommand>
{
    public DecideCaseCommandValidator()
    {
        RuleFor(c => c.Version).NotNull();
        RuleFor(c => c.Hidden).NotNull();
        RuleFor(c => c.Reason).NotEmpty().MaximumLength(ReportDecision.ReasonMaxLength);
    }
}

public sealed class DecideProfileCommandValidator : AbstractValidator<DecideProfileCommand>
{
    public DecideProfileCommandValidator()
    {
        RuleFor(c => c.Hidden).NotNull();
        RuleFor(c => c.Reason).NotEmpty().MaximumLength(ReportDecision.ReasonMaxLength);
    }
}

public sealed class ModerationCaseHandlers(
    IAccountsDbContext db, OperatorAccess operators, Moderators moderators, ModerationEmails emails, TimeProvider time,
    IOptions<AdministrationOptions> administration) :
    IRequestHandler<ListCasesQuery, ListPage<CaseSummaryDto>>,
    IRequestHandler<GetCaseQuery, CaseDto>,
    IRequestHandler<DecideCaseCommand, CaseDto>,
    IRequestHandler<DecideProfileCommand, CaseDto>
{
    private const int SummaryLength = 200;
    private const int OtherCases = 20;

    private static readonly ListOrder<ReportCase> Waiting =
        ListOrder<ReportCase>.By(c => c.UrgentAt ?? DateTime.MaxValue).ThenBy(c => c.OpenedAt).ThenBy(c => c.Id);
    private static readonly ListOrder<ReportCase> NewestDecision =
        ListOrder<ReportCase>.ByDescending(c => c.ClosedAt!.Value).ThenByDescending(c => c.Id);

    /// <summary>What a list needs of a case: not the whole text, nor the pictures.</summary>
    private sealed record CaseRow(
        string Id, string Product, string Kind, string? Summary, CaseState State, bool Hidden, bool Urgent, int Reports, DateTime OpenedAt,
        DateTime? ClosedAt, string AuthorWorkspaceId);

    private static readonly Expression<Func<ReportCase, CaseRow>> Row = c => new CaseRow(
        c.Id, c.Product, c.Kind, c.Title ?? (c.Text == null ? null : c.Text.Substring(0, SummaryLength)), c.State, c.Hidden,
        c.UrgentAt != null, c.Reports.Count, c.OpenedAt, c.ClosedAt, c.AuthorWorkspaceId);

    public async Task<ListPage<CaseSummaryDto>> Handle(ListCasesQuery request, CancellationToken cancellationToken)
    {
        operators.RequireOperator(request.Sub);
        var cases = db.ReportCases.AsNoTracking();
        var (order, rows) = request.Closed
            ? (NewestDecision, cases.Where(c => c.State == CaseState.Closed && c.ClosedAt != null))
            : (Waiting, cases.Where(c => c.State != CaseState.Closed));
        var page = await order.PageAsync(rows, Row, request.Cursor, request.Limit, cancellationToken);
        return page.With(await SummariesAsync(page.Items, cancellationToken));
    }

    public async Task<CaseDto> Handle(GetCaseQuery request, CancellationToken cancellationToken)
    {
        operators.RequireOperator(request.Sub);
        return await DescribeAsync(request.CaseId, request.AccountId, cancellationToken);
    }

    public async Task<CaseDto> Handle(DecideCaseCommand request, CancellationToken cancellationToken)
    {
        operators.RequireOperator(request.Sub);
        await db.RetryOnConflictAsync(async _ =>
        {
            var item = await db.ReportCases.Include(c => c.Reports).Include(c => c.Decisions)
                .FirstOrDefaultAsync(c => c.Id == request.CaseId, cancellationToken) ?? throw NotFound();
            if (item.Kind == ReportCase.ProfileKind && administration.Value.ManageIdentity)
                throw DomainException.Forbidden("administration-denied", "Profile decisions are managed by Administration.");
            if (item.Version != request.Version)
                throw DomainException.Conflict("case-changed", "Someone reported a newer version of this. Look at it before you decide.");
            return await DecideAsync(item, request.AccountId, request.Hidden!.Value, request.Reason, cancellationToken);
        }, cancellationToken);
        return await DescribeAsync(request.CaseId, request.AccountId, cancellationToken);
    }

    public async Task<CaseDto> Handle(DecideProfileCommand request, CancellationToken cancellationToken)
    {
        if (request.ReviewId is not { } review) operators.RequireOperator(request.Sub);
        else if (!await db.StaffDecisions.AnyAsync(d => (d.Id == review || d.Previous == review) && d.Stage == "approved" &&
                     d.Resource == "profiles" && d.Target == request.WorkspaceId && d.ActorId == request.AccountId &&
                     d.Action == (request.Hidden == true ? "hide" : "restore"), cancellationToken))
            throw DomainException.Forbidden("administration-denied", "A matching profile approval is required.");
        var id = await db.RetryOnConflictAsync(async _ =>
        {
            if (!await db.Workspaces.AnyAsync(w => w.Id == request.WorkspaceId && w.DeletedAt == null, cancellationToken))
                throw Workspace.NotFound();
            var item = await db.ReportCases.Include(c => c.Reports).Include(c => c.Decisions)
                .FirstOrDefaultAsync(c => c.Kind == ReportCase.ProfileKind && c.ItemId == request.WorkspaceId, cancellationToken);
            if (item is null)
                db.ReportCases.Add(item = ReportCase.Create(ReportCase.EveryProduct, ReportCase.ProfileKind, request.WorkspaceId,
                    request.WorkspaceId, time.GetUtcNow().UtcDateTime));
            return await DecideAsync(item, request.AccountId, request.Hidden!.Value, request.Reason, cancellationToken);
        }, cancellationToken);
        return await DescribeAsync(id, request.AccountId, cancellationToken);
    }

    private async Task<string> DecideAsync(
        ReportCase item, string moderatorId, bool hidden, string reason, CancellationToken cancellationToken)
    {
        var members = await db.Members.AsNoTracking().Where(m => m.WorkspaceId == item.AuthorWorkspaceId)
            .Join(db.Accounts, m => m.AccountId, a => a.Id, (m, a) => new { m.AccountId, a.Sub }).ToListAsync(cancellationToken);
        if (members.Any(m => m.AccountId == moderatorId) && await moderators.AnyOutsideAsync(item.AuthorWorkspaceId, cancellationToken))
            throw DomainException.Forbidden("own-content", "You can't decide about your own content or your team's.");
        if (hidden && item.Kind == ReportCase.ProfileKind && members.Count == 1 && operators.IsOperator(members[0].Sub))
            throw DomainException.Conflict("operator-account", "An operator's account can't be suspended.");
        await emails.AddAsync(item, item.Decide(moderatorId, hidden, reason, time.GetUtcNow().UtcDateTime), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return item.Id;
    }

    private async Task<CaseDto> DescribeAsync(string caseId, string moderatorId, CancellationToken cancellationToken)
    {
        db.ClearChanges();
        var item = await db.ReportCases.AsNoTracking().Include(c => c.Reports).Include(c => c.Decisions)
            .FirstOrDefaultAsync(c => c.Id == caseId, cancellationToken) ?? throw NotFound();
        var images = await db.ReportImages.AsNoTracking().Where(i => i.CaseId == caseId).OrderBy(i => i.Id)
            .Select(i => new ReportedImage(i.Type, i.Data)).ToListAsync(cancellationToken);
        var people = item.Reports.Select(r => r.ReporterAccountId)
            .Concat(item.Decisions.SelectMany(d => new[] { d.ModeratorAccountId, d.Appeal?.AccountId }).OfType<string>()).Distinct().ToList();
        var names = await db.Accounts.AsNoTracking().Where(a => people.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => a.Name, cancellationToken);
        var authors = await AuthorsAsync([item.AuthorWorkspaceId], cancellationToken);
        var own = await db.Members.AnyAsync(m => m.WorkspaceId == item.AuthorWorkspaceId && m.AccountId == moderatorId, cancellationToken);
        var authorHidden = await db.ProfileRestrictions.AnyAsync(
            r => r.ProfileId == item.AuthorWorkspaceId && r.Hidden, cancellationToken) || await db.ReportCases.AnyAsync(
            c => c.Kind == ReportCase.ProfileKind && c.ItemId == item.AuthorWorkspaceId && c.Hidden, cancellationToken);
        var others = await SummariesAsync(await db.ReportCases.AsNoTracking()
            .Where(c => c.AuthorWorkspaceId == item.AuthorWorkspaceId && c.Id != caseId)
            .OrderByDescending(c => c.OpenedAt).ThenByDescending(c => c.Id).Take(OtherCases).Select(Row)
            .ToListAsync(cancellationToken), cancellationToken);
        return new CaseDto(
            item.Id, item.Product, item.Kind, item.ItemId, item.Version, item.Url, item.Title, item.Text, item.Context, images, item.State,
            item.Hidden, item.UrgentAt is not null, item.OpenedAt, item.ClosedAt, own,
            !own || !await moderators.AnyOutsideAsync(item.AuthorWorkspaceId, cancellationToken), authors[item.AuthorWorkspaceId], authorHidden,
            item.Reports.OrderByDescending(r => r.CreatedAt).ThenBy(r => r.Id).Select(r => new CaseReportDto(
                r.Id, names[r.ReporterAccountId], r.Product, r.Category, r.Reason, r.CreatedAt, r.DecidedAt is null)).ToList(),
            item.Decisions.OrderByDescending(d => d.Id).Select(d => new CaseDecisionDto(
                d.Id, d.Hidden, d.Reason, d.ModeratorAccountId is { } moderator ? names[moderator] : null, d.DecidedAt,
                d.Appeal is { } appeal ? new CaseAppealDto(names[appeal.AccountId], appeal.Text, appeal.CreatedAt) : null)).ToList(),
            others)
        {
            IdentityDelegated = administration.Value.ManageIdentity,
            AccessDelegated = administration.Value.ManageAccess
        };
    }

    private async Task<List<CaseSummaryDto>> SummariesAsync(IReadOnlyList<CaseRow> rows, CancellationToken cancellationToken)
    {
        var authors = await AuthorsAsync(rows.Select(r => r.AuthorWorkspaceId).Distinct().ToList(), cancellationToken);
        return rows.Select(r => new CaseSummaryDto(
            r.Id, r.Product, r.Kind, r.Summary, r.State, r.Hidden, r.Urgent, r.Reports, r.OpenedAt, r.ClosedAt,
            authors[r.AuthorWorkspaceId])).ToList();
    }

    private Task<Dictionary<string, CaseAuthorDto>> AuthorsAsync(List<string> workspaceIds, CancellationToken cancellationToken) =>
        db.Workspaces.AsNoTracking().Where(w => workspaceIds.Contains(w.Id))
            .Select(w => new
            {
                w.Id, w.Kind, w.Slug,
                Name = w.Kind == WorkspaceKind.Team ? w.Name : w.Members
                    .Join(db.Accounts, m => m.AccountId, a => a.Id, (_, a) => a.Name).FirstOrDefault()
            })
            .ToDictionaryAsync(w => w.Id, w => new CaseAuthorDto(w.Id, w.Name ?? "", w.Kind, w.Slug), cancellationToken);

    private static DomainException NotFound() => DomainException.NotFound("case-not-found", "There is no such case.");
}
