using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Common;
using Accounts.Application.Email;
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

/// <param name="Subject">A person's subject, or <c>workspace/ws_…</c> for the Owners and Admins of a Team.</param>
/// <param name="Audience"><c>staff</c>, <c>owner</c> or <c>applicant</c>.</param>
public sealed record SupportRecipient(string Subject, string Audience);

/// <summary>
/// Something happened in a case of Administration, which knows people by their subject and has no addresses. Queues the emails.
/// They say where to look and nothing about the case. The same notice again changes nothing.
/// </summary>
/// <param name="Instance">The case's queue, which usually has the app's name.</param>
public sealed record SendSupportNoticeCommand(
    Guid Id, Guid CaseId, int Revision, string Instance, string Topic, DateTimeOffset CreatedAt, IReadOnlyList<SupportRecipient> Recipients)
    : IRequest<bool>;

public sealed class SendSupportNoticeCommandValidator : AbstractValidator<SendSupportNoticeCommand>
{
    public SendSupportNoticeCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();
        RuleFor(c => c.CaseId).NotEmpty();
        RuleFor(c => c.Instance).Matches(@"\A[a-z][a-z0-9-]{0,62}\z");
        RuleFor(c => c.Topic).Matches(@"\A[a-z][a-z0-9-]{0,63}\z");
        RuleFor(c => c.Recipients).NotNull().Must(r => r is null || r.Count <= 50);
        RuleForEach(c => c.Recipients).Must(r => r is { Subject.Length: > 0 and <= Account.SubMaxLength, Audience: "staff" or "owner" or "applicant" });
    }
}

/// <returns>False when the notice is for reviewers and none of them has an account, so that it stays open in Administration.</returns>
public sealed class SendSupportNoticeCommandHandler(IAccountsDbContext db, AppEmailQueue emails, ProductCatalog catalog,
    IOptions<ProfileSupportOptions> settings, TimeProvider time) : IRequestHandler<SendSupportNoticeCommand, bool>
{
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public Task<bool> Handle(SendSupportNoticeCommand request, CancellationToken cancellationToken) =>
        db.RetryOnConflictAsync(async _ =>
        {
            db.ClearChanges();
            var staff = false;
            // A person can be named directly and through one or more Teams. Queue once per account,
            // giving staff alerts and required owner notices priority over optional applicant email.
            var notified = new HashSet<string>();
            foreach (var person in request.Recipients.OrderBy(p => p.Audience switch { "staff" => 0, "owner" => 1, _ => 2 }))
                foreach (var account in await AccountsAsync(person.Subject, cancellationToken))
                {
                    if (!notified.Add(account)) continue;
                    if (person.Audience == "staff") { await TellStaffAsync(request, account, cancellationToken); staff = true; }
                    else await TellAsync(request, account, person.Audience == "owner", cancellationToken);
                }
            await db.SaveChangesAsync(cancellationToken);
            return staff || request.Topic == "response";
        }, cancellationToken);

    private Task<List<string>> AccountsAsync(string subject, CancellationToken ct)
    {
        const string team = "workspace/";
        if (!subject.StartsWith(team, StringComparison.Ordinal))
            return db.Accounts.Where(a => a.Sub == subject && a.DeletedAt == null).Select(a => a.Id).ToListAsync(ct);
        var id = subject[team.Length..];
        return db.Members.Where(m => m.WorkspaceId == id && (m.Role == WorkspaceRole.Owner || m.Role == WorkspaceRole.Admin) &&
                db.Workspaces.Any(w => w.Id == id && w.DeletedAt == null) && db.Accounts.Any(a => a.Id == m.AccountId && a.DeletedAt == null))
            .Select(m => m.AccountId).ToListAsync(ct);
    }

    private async Task TellStaffAsync(SendSupportNoticeCommand request, string account, CancellationToken ct)
    {
        var action = new AppEmailAction("Open Administration", settings.Value.ConsoleOrigin!);
        var urgent = request.Topic switch
        {
            "urgent" => "An urgent case is waiting for you",
            "deputy" => "Nobody has taken an urgent case yet",
            _ => request.Topic.StartsWith("overdue-", StringComparison.Ordinal) ? "A case is overdue" : null
        };
        if (urgent != null)
        {
            await AddAsync(account, $"support:{request.Id:N}:{account}",
                new AppEmailContent(urgent, $"It is in the queue \"{request.Instance}\".", null, action), Now, ct);
            return;
        }
        // One an hour, whatever comes in. What follows the first one waits for the next hour, so nothing goes unsaid.
        var hour = Now.Date.AddHours(Now.Hour);
        static string Key(DateTime hour, string account) => $"support-waiting:{hour:yyyy-MM-ddTHH}:{account}";
        if (await SentAsync(Key(hour, account), ct)) hour = hour.AddHours(1);
        await AddAsync(account, Key(hour, account), new AppEmailContent("Cases are waiting for you",
            "You get this at most once an hour while reports, requests, appeals or replies come in.", null, action),
            hour > Now ? hour : Now, ct);
    }

    private async Task TellAsync(SendSupportNoticeCommand request, string account, bool owner, CancellationToken ct)
    {
        var product = catalog.FindProduct(request.Instance) is null ? ReportCase.EveryProduct : request.Instance;
        var action = new AppEmailAction("Open Support", settings.Value.PublicOrigin!);
        var key = $"support:{request.Id:N}:{account}";
        if (owner)
            await AddAsync(account, key, new AppEmailContent("There is news about something you published",
                "Support has the decision or message, and how to answer or appeal.", null, action), Now, ct, product);
        else
            await emails.AddAsync(product, account, NotificationKind.AppActivity, new AppEmailContent("There is news about your request",
                "Support has the answer to what you reported or asked.", null, action), key, ct);
    }

    private Task<bool> SentAsync(string key, CancellationToken ct) => db.NotificationEmails.AnyAsync(e => e.IdempotencyKey == key, ct);

    private async Task AddAsync(string account, string key, AppEmailContent content, DateTime at, CancellationToken ct,
        string product = ReportCase.EveryProduct)
    {
        if (!await SentAsync(key, ct))
            db.NotificationEmails.Add(NotificationEmail.FromApp(
                NotificationKind.AppNotice, product, account, key, JsonSerializer.Serialize(content), at));
    }
}
