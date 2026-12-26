using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Accounts;
using Accounts.Application.Catalog;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Invitations;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Email;

/// <summary>What an app wants to tell someone. Accounts writes the email around it, as text and HTML.</summary>
/// <param name="Subject">One line.</param>
/// <param name="Intro">The opening, in plain text.</param>
/// <param name="Items">What it is about, for example the entries of a summary.</param>
/// <param name="Action">Where to go on in the app.</param>
public sealed record AppEmailContent(
    string Subject, string? Intro, IReadOnlyList<AppEmailItem>? Items, AppEmailAction? Action);

public sealed record AppEmailItem(string Title, string? Text, string? Url);

public sealed record AppEmailAction(string Label, string Url);

/// <summary>What became of an app's email: <c>queued</c>, or <c>skipped</c> with the reason.</summary>
public sealed record AppEmailResultDto(string Status, string? Reason = null)
{
    public static readonly AppEmailResultDto Queued = new("queued");
    public static readonly AppEmailResultDto TurnedOff = new("skipped", "turned-off");
    public static readonly AppEmailResultDto NoVerifiedEmail = new("skipped", "no-verified-email");
    public static readonly AppEmailResultDto UnknownAccount = new("skipped", "unknown-account");
}

/// <summary>
/// Queues an app's email to one person (<c>POST /v1/emails</c>, saas-design.md 12.17), unless they turned that kind off
/// or have no verified address. The same product and idempotency key queue one email. Links must open the app itself
/// (<c>App:ProductLinks:&lt;product&gt;:AppUrl</c>).
/// </summary>
/// <param name="Kind"><c>AppActivity</c> or <c>AppDigest</c>. Accounts adds an <c>AppNotice</c> with the decision it is about.</param>
public sealed record QueueAppEmailCommand(
    string Product, string AccountSub, NotificationKind Kind, AppEmailContent Content, string IdempotencyKey)
    : IRequest<AppEmailResultDto>;

public sealed class QueueAppEmailCommandValidator : AbstractValidator<QueueAppEmailCommand>
{
    public const int MaxItems = 50;

    public QueueAppEmailCommandValidator()
    {
        RuleFor(c => c.AccountSub).NotEmpty().MaximumLength(Account.SubMaxLength);
        RuleFor(c => c.Kind).Must(k => k is NotificationKind.AppActivity or NotificationKind.AppDigest);
        RuleFor(c => c.IdempotencyKey).NotEmpty().MaximumLength(NotificationEmail.IdempotencyKeyMaxLength);
        RuleFor(c => c.Content.Subject).NotEmpty().MaximumLength(150).Must(OneLine).WithMessage("The subject must be one line.")
            .OverridePropertyName("subject");
        RuleFor(c => c.Content.Intro).MaximumLength(2000).OverridePropertyName("intro");
        RuleFor(c => c.Content.Items).Must(items => items is null || items.Count <= MaxItems)
            .WithMessage($"At most {MaxItems} items.").OverridePropertyName("items");
        RuleForEach(c => c.Content.Items).ChildRules(item =>
        {
            item.RuleFor(i => i.Title).NotEmpty().MaximumLength(200).Must(OneLine).WithMessage("A title must be one line.");
            item.RuleFor(i => i.Text).MaximumLength(1000);
            item.RuleFor(i => i.Url).MaximumLength(2000);
        }).OverridePropertyName("items");
        When(c => c.Content.Action is not null, () =>
        {
            RuleFor(c => c.Content.Action!.Label).NotEmpty().MaximumLength(60).Must(OneLine)
                .WithMessage("The action's label must be one line.").OverridePropertyName("action.label");
            RuleFor(c => c.Content.Action!.Url).NotEmpty().MaximumLength(2000).OverridePropertyName("action.url");
        });
    }

    private static bool OneLine(string? text) => text is null || !text.Any(char.IsControl);
}

public sealed class QueueAppEmailCommandHandler(AppEmailQueue emails, IOptions<AppOptions> app)
    : IRequestHandler<QueueAppEmailCommand, AppEmailResultDto>
{
    public Task<AppEmailResultDto> Handle(QueueAppEmailCommand request, CancellationToken cancellationToken)
    {
        var links = (request.Content.Items ?? []).Select(i => i.Url).Append(request.Content.Action?.Url).OfType<string>();
        if (links.Any(link => !app.Value.IsAppLink(request.Product, link)))
            throw DomainException.Invalid("invalid-link", "Links must open the app that sends the email, at its configured address.");
        return emails.QueueAsync(request.Product, request.AccountSub, request.Kind, request.Content, request.IdempotencyKey, cancellationToken);
    }
}

/// <summary>Queues an email that a person can turn off, for an app or for Accounts itself.</summary>
public sealed class AppEmailQueue(IAccountsDbContext db, TimeProvider time)
{
    public async Task<AppEmailResultDto> QueueAsync(
        string product, string sub, NotificationKind kind, AppEmailContent content, string idempotencyKey, CancellationToken cancellationToken)
    {
        var account = await db.Accounts.AsNoTracking()
            .Where(a => a.Sub == sub && a.DeletedAt == null)
            .Select(a => new { a.Id, a.Email, a.EmailVerified })
            .FirstOrDefaultAsync(cancellationToken);
        if (account is null)
            return AppEmailResultDto.UnknownAccount;
        if (!account.EmailVerified || account.Email.Length == 0)
            return AppEmailResultDto.NoVerifiedEmail;

        return await db.RetryOnConflictAsync(async _ =>
        {
            var result = await AddAsync(product, account.Id, kind, content, idempotencyKey, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return result;
        }, cancellationToken);
    }

    /// <summary>
    /// The same for an account, with the caller's own changes to save. Whether it has a verified address is looked at again
    /// when the email is sent.
    /// </summary>
    public async Task<AppEmailResultDto> AddAsync(
        string product, string accountId, NotificationKind kind, AppEmailContent content, string idempotencyKey, CancellationToken cancellationToken)
    {
        var preferences = await db.PreferencesForUpdateAsync(accountId, cancellationToken);
        if (!preferences.Wants(kind))
            return AppEmailResultDto.TurnedOff;
        if (!await db.NotificationEmails.AnyAsync(e => e.Product == product && e.IdempotencyKey == idempotencyKey, cancellationToken))
            db.NotificationEmails.Add(NotificationEmail.FromApp(
                kind, product, accountId, idempotencyKey, JsonSerializer.Serialize(content), time.GetUtcNow().UtcDateTime));
        return AppEmailResultDto.Queued;
    }
}

/// <summary>People who want summaries (<c>GET /v1/digests/recipients</c>), by their <c>sub</c>, a page at a time.</summary>
public sealed record DigestRecipientsDto(IReadOnlyList<string> Recipients, string? NextCursor);

public sealed record ListDigestRecipientsQuery(string Product, DigestFrequency Period, string? After, int Limit) : IRequest<DigestRecipientsDto>;

public sealed class ListDigestRecipientsQueryValidator : AbstractValidator<ListDigestRecipientsQuery>
{
    public const int MaxPageSize = 500;

    public ListDigestRecipientsQueryValidator()
    {
        RuleFor(q => q.Period).Must(p => p is DigestFrequency.Daily or DigestFrequency.Weekly)
            .WithMessage("The period is daily or weekly.");
        RuleFor(q => q.After).MaximumLength(Ids.MaxLength);
        RuleFor(q => q.Limit).InclusiveBetween(1, MaxPageSize);
    }
}

public sealed class ListDigestRecipientsQueryHandler : IRequestHandler<ListDigestRecipientsQuery, DigestRecipientsDto>
{
    private readonly IAccountsDbContext _db;

    private readonly ProductCatalog _catalog;

    public ListDigestRecipientsQueryHandler(IAccountsDbContext db, ProductCatalog catalog)
    {
        _db = db;
        _catalog = catalog;
    }

    public async Task<DigestRecipientsDto> Handle(ListDigestRecipientsQuery request, CancellationToken cancellationToken)
    {
        var after = request.After ?? "";
        var page = await _db.NotificationPreferences.AsNoTracking()
            .Where(p => p.Digest == request.Period && string.Compare(p.AccountId, after) > 0)
            .Join(_db.Accounts.AsNoTracking().Where(a => a.DeletedAt == null && a.EmailVerified && a.Email != ""),
                p => p.AccountId, a => a.Id, (_, a) => new { a.Id, a.Sub })
            .OrderBy(a => a.Id)
            .Take(request.Limit + 1)
            .ToListAsync(cancellationToken);
        var more = page.Count > request.Limit;
        var people = more ? page[..request.Limit] : page;
        // Advance by the scanned page even if nobody on that page is admitted.
        var cursor = more ? people[^1].Id : null;
        if (_catalog.HasInstanceBindings)
        {
            if (_catalog.FindProduct(request.Product) is not { } instance)
                return new DigestRecipientsDto([], null);
            var admitted = await InstanceMembership.AdmittedAccountsAsync(_db, instance,
                people.ToDictionary(p => p.Id, p => p.Sub), cancellationToken);
            people = people.Where(p => admitted.Contains(p.Id)).ToList();
        }
        return new DigestRecipientsDto(people.Select(p => p.Sub).ToList(), cursor);
    }
}

/// <summary>
/// Turns one kind of email off from an unsubscribe link, without signing in. The link's token is the person's own
/// (<see cref="NotificationPreferences.UnsubscribeToken"/>), or the invited address's
/// (<see cref="InvitedAddress.UnsubscribeToken"/>), which may have no account.
/// </summary>
public sealed record UnsubscribeCommand(string Token, NotificationKind Kind) : IRequest;

public sealed class UnsubscribeCommandValidator : AbstractValidator<UnsubscribeCommand>
{
    public UnsubscribeCommandValidator() => RuleFor(c => c.Token).MaximumLength(NotificationPreferences.UnsubscribeTokenMaxLength);
}

public sealed class UnsubscribeCommandHandler : IRequestHandler<UnsubscribeCommand>
{
    private readonly IAccountsDbContext _db;
    private readonly TimeProvider _time;

    public UnsubscribeCommandHandler(IAccountsDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public Task Handle(UnsubscribeCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            if (request.Token.Length == 0)
                throw UnknownLink();
            var now = _time.GetUtcNow().UtcDateTime;
            if (request.Kind == NotificationKind.AppInvitation)
                (await _db.InvitedAddresses.FirstOrDefaultAsync(a => a.UnsubscribeToken == request.Token, cancellationToken)
                    ?? throw UnknownLink()).Block(now);
            else
                (await _db.NotificationPreferences.FirstOrDefaultAsync(p => p.UnsubscribeToken == request.Token, cancellationToken)
                    ?? throw UnknownLink()).TurnOff(request.Kind, now);
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);

    private static DomainException UnknownLink() => DomainException.NotFound("unsubscribe-link-not-found",
        "This link isn't valid any more. Sign in to choose which emails you get.");
}
