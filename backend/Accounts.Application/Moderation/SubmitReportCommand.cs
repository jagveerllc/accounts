using System.Text.RegularExpressions;
using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Profiles;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Moderation;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Moderation;

/// <summary>Who published an item: a person (<paramref name="Sub"/>) or a Team (<paramref name="WorkspaceId"/>).</summary>
public sealed record ReportedAuthor(string? Sub, string? WorkspaceId);

/// <param name="Data">Base64 in JSON.</param>
public sealed record ReportedImage(string Type, byte[] Data);

/// <summary>A copy of the item, as the person who reports it sees it. Without an author for a profile or an agent.</summary>
public sealed record ReportedItem(
    string Kind, string Id, string Version, ReportedAuthor? Author, string Url, string? Title, string? Text, string? Context,
    IReadOnlyList<ReportedImage>? Images);

/// <summary>
/// A person reports something they saw in <paramref name="Product"/> (<c>POST /v1/reports</c>, saas-design.md 12.18). The
/// third different person hides it until a moderator looks. Sending the same report again changes nothing.
/// </summary>
/// <param name="Reporter">The person's subject.</param>
public sealed record SubmitReportCommand(
    string Product, string Reporter, ReportCategory? Category, string? Reason, ReportedItem Item, Guid? RequestId = null) : IRequest<SubmittedReport>;

/// <param name="Created">False when the person already has a report waiting on this item.</param>
public sealed record SubmittedReport(string Id, bool Created);

public sealed partial class SubmitReportCommandValidator : AbstractValidator<SubmitReportCommand>
{
    public SubmitReportCommandValidator(IOptions<AppOptions> app)
    {
        RuleFor(c => c.RequestId).NotEqual(Guid.Empty);
        RuleFor(c => c.Reporter).NotEmpty().MaximumLength(Account.SubMaxLength);
        RuleFor(c => c.Category).NotNull().IsInEnum();
        RuleFor(c => c.Reason).MaximumLength(Report.ReasonMaxLength);
        RuleFor(c => c.Reason).NotEmpty().When(c => c.Category == ReportCategory.Other).WithMessage("Say what is wrong with it.");
        RuleFor(c => c.Item).NotNull();
        When(c => c.Item is not null, () =>
        {
            RuleFor(c => c.Item.Kind).NotNull().Must(k => k is not null && KindPattern().IsMatch(k))
                .WithMessage($"item.kind is 1 to {ReportCase.KindMaxLength} lowercase letters and hyphens.");
            RuleFor(c => c.Item.Id).NotEmpty().MaximumLength(ReportCase.ItemIdMaxLength).Must(NoControls).WithMessage("item.id has a control character.");
            RuleFor(c => c.Item.Version).NotEmpty().MaximumLength(ReportCase.VersionMaxLength).Must(NoControls)
                .WithMessage("item.version has a control character.");
            RuleFor(c => c.Item.Url).NotEmpty().MaximumLength(ReportCase.UrlMaxLength)
                .Must((c, url) => app.Value.IsAppLink(c.Product, url))
                .WithMessage("item.url isn't on the app's own address.");
            RuleFor(c => c.Item.Title).MaximumLength(ReportCase.TitleMaxLength);
            RuleFor(c => c.Item.Text).MaximumLength(ReportCase.TextMaxLength);
            RuleFor(c => c.Item.Context).MaximumLength(ReportCase.ContextMaxLength);
            RuleFor(c => c.Item.Images).Must(i => i is null || i.Count <= ReportImage.MaxCount)
                .WithMessage($"item.images has at most {ReportImage.MaxCount} pictures.");
            RuleForEach(c => c.Item.Images)
                .Must(i => i?.Data is { Length: <= ReportImage.MaxBytes } && ReportImage.IsPicture(i.Type, i.Data))
                .WithMessage("A picture is a WebP, JPEG or PNG of at most 300 KB.");
            RuleFor(c => c.Item.Author).Must((c, author) => c.Item.Kind is ReportCase.ProfileKind or ReportCase.AgentKind
                    ? author is null
                    : author is not null && string.IsNullOrEmpty(author.Sub) != string.IsNullOrEmpty(author.WorkspaceId))
                .WithMessage("item.author has a sub or a workspaceId, and is left out for a profile or an agent.");
        });
    }

    private static bool NoControls(string? value) => value is null || !value.Any(char.IsControl);

    [GeneratedRegex(@"\A[a-z-]{1,32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KindPattern();
}

public sealed class SubmitReportCommandHandler(IAccountsDbContext db, ModerationEmails emails, TimeProvider time,
    IOptions<ProfileSupportOptions> options, IProfileSupport support)
    : IRequestHandler<SubmitReportCommand, SubmittedReport>
{
    public Task<SubmittedReport> Handle(SubmitReportCommand request, CancellationToken cancellationToken)
    {
        var policy = options.Value;
        if (policy.Enabled && request.Item.Kind is ReportCase.ProfileKind or ReportCase.AgentKind)
        {
            if (policy.LegacyDisabled && request.RequestId is null)
                throw DomainException.Invalid("validation", "A stable request ID is required.");
            return ForwardAsync(request, cancellationToken);
        }
        if (policy.LegacyDisabled)
            throw DomainException.Forbidden("administration-denied", "Reporting has moved to Support.");

        // Two people can report at once: the case's revision or its unique key makes the second try again.
        return db.RetryOnConflictAsync(_ => db.InTransactionAsync(ct => SubmitAsync(request, ct), cancellationToken), cancellationToken);
    }

    private async Task<(string Reporter, string Workspace)> ResolveAsync(SubmitReportCommand request, CancellationToken ct)
    {
        var reporterId = await db.Accounts.Where(a => a.Sub == request.Reporter && a.DeletedAt == null)
            .Select(a => a.Id).FirstOrDefaultAsync(ct) ?? throw Unknown("There is no account for the reporter.");
        var item = request.Item;
        var authorId = await AuthorAsync(request.Product, item).FirstOrDefaultAsync(ct)
            ?? throw Unknown("There is no account or team for the item.");
        if (await db.Members.AnyAsync(m => m.WorkspaceId == authorId && m.AccountId == reporterId, ct))
            throw DomainException.Invalid("own-content", "You can't report your own content or your team's.");

        return (reporterId, authorId);
    }

    private async Task<SubmittedReport> ForwardAsync(SubmitReportCommand request, CancellationToken ct)
    {
        var (_, workspace) = await ResolveAsync(request, ct);
        var target = await db.Workspaces.AsNoTracking().Where(w => w.Id == workspace && w.DeletedAt == null)
            .Select(w => new
            {
                w.Kind, Owner = (from m in db.Members
                                 join a in db.Accounts on m.AccountId equals a.Id
                                 where m.WorkspaceId == w.Id && m.Role == WorkspaceRole.Owner && a.DeletedAt == null
                                 orderby m.AccountId select a.Sub).FirstOrDefault()
            }).SingleOrDefaultAsync(ct);
        if (target?.Owner == null || target.Owner.StartsWith("workspace/", StringComparison.Ordinal))
            throw Unknown("There is no active owner for this profile.");
        var author = target.Kind == WorkspaceKind.Personal ? target.Owner : "workspace/" + workspace;
        var item = request.Item;
        var summary = item.Title ?? item.Text;
        if (summary?.Length > 500) summary = summary[..500];
        var ticket = await support.ReportAsync(new ProfileNotice(request.RequestId ?? Guid.NewGuid(), request.Reporter,
            request.Category!.Value.ToString().ToLowerInvariant(), request.Reason, item.Kind, item.Id, item.Version,
            author, true, summary, new ProfileCopy(item.Url, item.Text, item.Context, item.Images)), ct);
        return new SubmittedReport(ticket.ToString("D"), Created: true);
    }

    private async Task<SubmittedReport> SubmitAsync(SubmitReportCommand request, CancellationToken ct)
    {
        db.ClearChanges();
        var now = time.GetUtcNow().UtcDateTime;
        var (reporterId, authorId) = await ResolveAsync(request, ct);
        var item = request.Item;
        var product = item.Kind == ReportCase.ProfileKind ? ReportCase.EveryProduct : request.Product;
        var reported = await db.ReportCases.Include(c => c.Reports).Include(c => c.Decisions)
            .FirstOrDefaultAsync(c => c.Product == product && c.Kind == item.Kind && c.ItemId == item.Id, ct);
        if (reported?.OpenReportBy(reporterId) is { } waiting)
            return new SubmittedReport(waiting.Id, Created: false);

        var since = now.AddDays(-1);
        if (await db.Reports.CountAsync(r => r.ReporterAccountId == reporterId && r.CreatedAt > since, ct) >= Report.DailyLimit)
            throw DomainException.TooMany("too-many-reports", $"You can send {Report.DailyLimit} reports a day. Try again tomorrow.");

        if (reported is null)
            db.ReportCases.Add(reported = ReportCase.Create(request.Product, item.Kind, item.Id, authorId, now));
        if (reported.KeepCopy(new ReportedCopy(item.Version, item.Url, item.Title, item.Text, item.Context)))
        {
            await db.ReportImages.Where(i => i.CaseId == reported.Id).ExecuteDeleteAsync(ct);
            db.ReportImages.AddRange((item.Images ?? []).Select(i => ReportImage.Create(reported.Id, i.Type, i.Data)));
        }
        var (report, hidden) = reported.AddReport(reporterId, request.Product, request.Category!.Value, request.Reason, now);
        if (hidden is not null)
            await emails.AddAsync(reported, hidden, ct);
        await db.SaveChangesAsync(ct);
        return new SubmittedReport(report.Id, Created: true);
    }

    /// <summary>The workspace that published the item: a Team, or a person's Personal workspace.</summary>
    private IQueryable<string> AuthorAsync(string product, ReportedItem item)
    {
        var live = db.Workspaces.AsNoTracking().Where(w => w.DeletedAt == null);
        if (item.Kind == ReportCase.AgentKind)
            // The app's own, or one that was removed: only its profile is left, and the apps that know it.
            return db.Profiles.Where(p => p.Id == item.Id && p.Id != p.WorkspaceId &&
                    (db.Agents.Any(a => a.Id == p.Id)
                        ? db.Agents.Any(a => a.Id == p.Id && a.Product == product)
                        : db.ProfileReaders.Any(r => r.ProfileId == p.Id && r.Product == product)))
                .OrderBy(p => p.Id).Join(live, p => p.WorkspaceId, w => w.Id, (_, w) => w.Id);
        if (item.Author?.Sub is { Length: > 0 } sub)
            return live.Where(w => w.Kind == WorkspaceKind.Personal &&
                                   w.Members.Any(m => db.Accounts.Any(a => a.Id == m.AccountId && a.Sub == sub && a.DeletedAt == null)))
                .OrderBy(w => w.Id).Select(w => w.Id);
        var id = item.Kind == ReportCase.ProfileKind ? item.Id : item.Author!.WorkspaceId;
        return live.Where(w => w.Id == id).OrderBy(w => w.Id).Select(w => w.Id);
    }

    private static DomainException Unknown(string message) => DomainException.Invalid("unknown-person", message);
}
