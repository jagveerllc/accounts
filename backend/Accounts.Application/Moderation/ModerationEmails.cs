using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Accounts;
using Accounts.Application.Common;
using Accounts.Application.Email;
using Accounts.Application.Profiles;
using Accounts.Domain.Accounts;
using Accounts.Domain.Moderation;
using Accounts.Domain.Workspaces;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Moderation;

/// <summary>
/// Tells people what was decided (saas-design.md 12.18). The author gets a notice nobody can turn off, for a Team its
/// Owners and Admins, which never says who reported the item or how many did. Whoever reported it gets one message, once a
/// moderator has decided, which says nothing but the outcome.
/// </summary>
public sealed class ModerationEmails(IAccountsDbContext db, AppEmailQueue emails, IOptions<AppOptions> app)
{
    private const int SummaryLength = 200;

    /// <summary>Adds the emails about a decision that isn't saved yet, for the caller to save with it.</summary>
    public async Task AddAsync(ReportCase item, ReportDecision decision, CancellationToken cancellationToken)
    {
        await AddForAuthorAsync(item, decision, cancellationToken);
        if (decision.ModeratorAccountId is null)
            return;
        // An answer to an appeal finds these reports decided already, so nobody hears about one twice.
        foreach (var report in item.Reports.Where(r => r.DecidedAt == decision.DecidedAt))
            await emails.AddAsync(report.Product, report.ReporterAccountId, NotificationKind.AppActivity,
                new AppEmailContent("We looked at what you reported and " + (decision.Hidden ? "hid it" : "left it up"),
                    "Thank you for telling us.", null, null),
                $"report:{report.Id}:{item.Revision}", cancellationToken);
    }

    /// <summary>None when the item was visible and stays visible: nobody told the author about those reports.</summary>
    private async Task AddForAuthorAsync(ReportCase item, ReportDecision decision, CancellationToken cancellationToken)
    {
        var before = item.Decisions.Where(d => d != decision).MaxBy(d => d.Id);
        if (!decision.Hidden && before is not { Hidden: true })
            return;

        var team = await db.Workspaces.Where(w => w.Id == item.AuthorWorkspaceId && w.Kind == WorkspaceKind.Team)
            .Select(w => w.Name).FirstOrDefaultAsync(cancellationToken);
        var managers = await db.Members
            .Where(m => m.WorkspaceId == item.AuthorWorkspaceId && (m.Role == WorkspaceRole.Owner || m.Role == WorkspaceRole.Admin))
            .Select(m => m.AccountId).ToListAsync(cancellationToken);
        var content = Content(item, decision, before, team is null ? "Your" : team + "'s", app.Value.BuildUrl("/decisions"));
        db.NotificationEmails.AddRange(managers.Select(id => NotificationEmail.FromApp(
            NotificationKind.AppNotice, item.Product, id, $"decision:{item.Id}:{item.Revision}:{id}",
            JsonSerializer.Serialize(content), decision.DecidedAt)));
    }

    private static AppEmailContent Content(ReportCase item, ReportDecision decision, ReportDecision? before, string whose, string url)
    {
        var what = $"{whose} {item.Kind.Replace('-', ' ')}";
        var (subject, intro) = decision switch
        {
            { ModeratorAccountId: null } =>
                ($"{what} is hidden for now", "Several people reported it, so it is hidden until a moderator has looked at it."),
            { Hidden: false } => ($"{what} is visible again", decision.Reason),
            _ => (before is { Hidden: true } ? $"{what} stays hidden" : $"{what} was hidden", decision.Reason + "\n\n" +
                (item.Kind == ReportCase.ProfileKind ? "Everything published there is hidden in every app, and nothing new can be published.\n\n" : "") +
                (before?.Appeal is null ? $"You can appeal within {ReportAppeal.Window.Days} days." : "This answers the appeal, so it is final."))
        };
        var summary = string.Join(' ', (item.Title ?? item.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return new AppEmailContent(subject, intro,
            summary.Length == 0 ? null : [new AppEmailItem(summary.Length > SummaryLength ? summary[..SummaryLength] + "…" : summary, null, item.Url)],
            new AppEmailAction("See the decision", url));
    }
}

/// <summary>
/// Emails each moderator once a day while reports or appeals wait that they can decide on, and again within an hour when one
/// became urgent since (<see cref="ReportCase.UrgentAt"/>). Run with the maintenance, so the first one of a day comes soon
/// after the report.
/// </summary>
/// <returns>How many emails were queued.</returns>
public sealed record RemindModeratorsCommand : IRequest<int>;

public sealed class RemindModeratorsCommandHandler(
    IAccountsDbContext db, Moderators moderators, IOptions<AppOptions> app, TimeProvider time, IOptions<ProfileSupportOptions> support)
    : IRequestHandler<RemindModeratorsCommand, int>
{
    public async Task<int> Handle(RemindModeratorsCommand request, CancellationToken cancellationToken)
    {
        if (support.Value.LegacyDisabled) return 0;
        var now = time.GetUtcNow().UtcDateTime;
        var queued = 0;
        foreach (var moderatorId in await moderators.All.Select(a => a.Id).ToListAsync(cancellationToken))
        {
            var waiting = await moderators.CasesFor(moderatorId).Where(c => c.State != CaseState.Closed).GroupBy(_ => 1)
                .Select(all => new { Count = all.Count(), Urgent = all.Count(c => c.UrgentAt != null), LastUrgent = all.Max(c => c.UrgentAt) })
                .FirstOrDefaultAsync(cancellationToken);
            if (waiting is null)
                continue;
            var told = await db.NotificationEmails
                .Where(e => e.Product == ReportCase.EveryProduct && e.AccountId == moderatorId && e.IdempotencyKey!.StartsWith(KeyPrefix))
                .MaxAsync(e => (DateTime?)e.CreatedAt, cancellationToken);
            if (told?.Date == now.Date && !(waiting.LastUrgent > told))
                continue;
            // One an hour at most, also when two servers do this at once.
            var key = $"{KeyPrefix}{now:yyyy-MM-ddTHH}:{moderatorId}";
            if (await db.NotificationEmails.AnyAsync(e => e.Product == ReportCase.EveryProduct && e.IdempotencyKey == key, cancellationToken))
                continue;
            var content = new AppEmailContent(Subject(waiting.Count, waiting.Urgent),
                "You get this at most once a day while something waits, and at most once an hour when something urgent comes in: " +
                "what someone called unsafe, illegal or malware, and what several reports have hidden.", null,
                new AppEmailAction("Open the reports", app.Value.BuildUrl("/moderation")));
            db.NotificationEmails.Add(NotificationEmail.FromApp(
                NotificationKind.AppNotice, ReportCase.EveryProduct, moderatorId, key, JsonSerializer.Serialize(content), now));
            queued++;
        }
        await db.SaveChangesAsync(cancellationToken);
        return queued;
    }

    private const string KeyPrefix = "reports-waiting:";

    private static string Subject(int count, int urgent) => (count, urgent) switch
    {
        (1, 0) => "A report is waiting for you",
        (1, _) => "An urgent report is waiting for you",
        (_, 0) => $"{count} reports are waiting for you",
        _ => $"{count} reports are waiting for you, {urgent} urgent"
    };
}
