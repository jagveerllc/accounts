using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Moderation;
using FluentValidation;
using Jagveer.Platform.Contracts.Accounts;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.BugReports;

/// <summary>Settings from the <c>BugReports</c> configuration section.</summary>
public sealed class BugReportOptions
{
    public const string SectionName = "BugReports";

    /// <summary>
    /// Who gets what people report with "Report a bug", in every app and in the account center. Empty: nobody can report one,
    /// and the menus don't offer it.
    /// </summary>
    public string? Email { get; set; }

    public bool Open => !string.IsNullOrWhiteSpace(Email);
}

/// <summary>
/// Queues the email about something that is wrong with an app (<c>POST /v1/bug-reports</c>, saas-design.md 12.17) or with the
/// account center itself. What the person wrote, the picture and the log are kept only until that email is sent.
/// </summary>
/// <param name="Product">The app, or <see cref="ReportCase.EveryProduct"/> for the account center.</param>
public sealed record SendBugReportCommand(string Product, BugReport Report) : IRequest;

public sealed class SendBugReportCommandValidator : AbstractValidator<SendBugReportCommand>
{
    public SendBugReportCommandValidator() => RuleFor(c => c.Report).Custom((report, context) =>
    {
        if (report.FindError() is { } error)
            context.AddFailure(error);
    });
}

public sealed class SendBugReportCommandHandler(IAccountsDbContext db, IOptions<BugReportOptions> options, TimeProvider time)
    : IRequestHandler<SendBugReportCommand>
{
    /// <summary>Of one person in 24 hours, about every app together.</summary>
    public const int DailyLimit = 20;

    public async Task Handle(SendBugReportCommand request, CancellationToken cancellationToken)
    {
        if (!options.Value.Open)
            throw DomainException.NotFound("bug-reports-off", "Bug reports can't be sent here.");
        var reporterId = await db.Accounts.Where(a => a.Sub == request.Report.Reporter && a.DeletedAt == null)
                             .Select(a => a.Id).FirstOrDefaultAsync(cancellationToken)
                         ?? throw DomainException.Invalid("unknown-person", "There is no account for the reporter.");

        var now = time.GetUtcNow().UtcDateTime;
        var since = now.AddDays(-1);
        if (await db.NotificationEmails.CountAsync(
                e => e.AccountId == reporterId && e.Kind == NotificationKind.BugReport && e.CreatedAt > since, cancellationToken) >= DailyLimit)
            throw DomainException.TooMany("too-many-bug-reports", $"You can send {DailyLimit} bug reports a day. Try again tomorrow.");
        db.NotificationEmails.Add(NotificationEmail.BugReport(request.Product, reporterId, JsonSerializer.Serialize(request.Report), now));
        await db.SaveChangesAsync(cancellationToken);
    }
}
