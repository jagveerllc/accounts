using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Common;
using Accounts.Application.Invitations;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Invitations;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Email;

/// <summary>
/// Queues the email to an address someone shared something with in an app (<c>POST /v1/emails/invitations</c>,
/// saas-design.md 12.17). The address may have no account, so Accounts writes every word but the title, names the sender
/// with their verified address, and limits how many go out per sender and per address. The answer never tells whether
/// the address has an account. The same product and idempotency key queue one email.
/// </summary>
/// <param name="FromSub">Who shares it.</param>
/// <param name="Title">What they share, as it is called in the app.</param>
/// <param name="Url">Where it opens in the app (<c>App:ProductLinks:&lt;product&gt;:AppUrl</c>).</param>
public sealed record QueueInvitationEmailCommand(
    string Product, string FromSub, string Address, string Title, string Url, string IdempotencyKey) : IRequest<AppEmailResultDto>;

public interface IInvitationMailbox
{
    bool IsValid(string? address);
}

public sealed class QueueInvitationEmailCommandValidator : AbstractValidator<QueueInvitationEmailCommand>
{
    public QueueInvitationEmailCommandValidator(IInvitationMailbox mailbox)
    {
        RuleFor(c => c.FromSub).NotEmpty().MaximumLength(Account.SubMaxLength);
        RuleFor(c => c.Address).NotEmpty().MaximumLength(Invitation.EmailMaxLength).Must(mailbox.IsValid)
            .WithMessage("Enter a single email address.");
        RuleFor(c => c.Title).NotEmpty().MaximumLength(200).Must(title => title is null || !title.Any(char.IsControl))
            .WithMessage("The title must be one line.");
        RuleFor(c => c.Url).NotEmpty().MaximumLength(2000);
        RuleFor(c => c.IdempotencyKey).NotEmpty().MaximumLength(NotificationEmail.IdempotencyKeyMaxLength);
    }
}

public sealed class QueueInvitationEmailCommandHandler : IRequestHandler<QueueInvitationEmailCommand, AppEmailResultDto>
{
    private readonly PrivacyHashes _hashes;
    private readonly IAccountsDbContext _db;
    private readonly ProductCatalog _catalog;
    private readonly AppOptions _app;
    private readonly TimeProvider _time;

    public QueueInvitationEmailCommandHandler(
        PrivacyHashes hashes, IAccountsDbContext db, ProductCatalog catalog, IOptions<AppOptions> app, TimeProvider time)
    {
        _hashes = hashes;
        _db = db;
        _catalog = catalog;
        _app = app.Value;
        _time = time;
    }

    public async Task<AppEmailResultDto> Handle(QueueInvitationEmailCommand request, CancellationToken cancellationToken)
    {
        if (!_app.IsAppLink(request.Product, request.Url))
            throw DomainException.Invalid("invalid-link", "Links must open the app that sends the email, at its configured address.");

        var sender = await _db.Accounts.AsNoTracking()
            .Where(a => a.Sub == request.FromSub && a.DeletedAt == null)
            .Select(a => new { a.Id, a.Name, a.Email, a.EmailVerified })
            .FirstOrDefaultAsync(cancellationToken);
        if (sender is null)
            return AppEmailResultDto.UnknownAccount;
        if (!sender.EmailVerified || sender.Email.Length == 0)
            return AppEmailResultDto.NoVerifiedEmail;

        return await _db.RetryOnConflictAsync(async _ =>
        {
            if (await _db.NotificationEmails.AnyAsync(
                    e => e.Product == request.Product && e.IdempotencyKey == request.IdempotencyKey, cancellationToken))
                return AppEmailResultDto.Queued;

            var now = _time.GetUtcNow().UtcDateTime;
            var address = await _db.InvitedAddressForUpdateAsync(_hashes, request.Address, now, cancellationToken);
            if (address.IsBlocked)
                return AppEmailResultDto.TurnedOff;
            await _db.EnsureMayInviteAsync(sender.Id, now, cancellationToken);
            address.Invite(now);

            var to = request.Address.Trim();
            var product = _catalog.ProductName(request.Product);
            var name = sender.Name.Length > 0 ? sender.Name : sender.Email;
            var content = new AppEmailContent(
                $"{name} shared \"{request.Title}\" with you",
                $"{name} ({sender.Email}) shared \"{request.Title}\" with you in {product}.\n\n" +
                $"Sign in with this email address ({to}) to open it, or create an account with it. " +
                "If you weren't expecting this, you can ignore this email.",
                null, new AppEmailAction($"Open in {product}", request.Url));
            _db.NotificationEmails.Add(NotificationEmail.Invitation(
                request.Product, sender.Id, to, request.IdempotencyKey, JsonSerializer.Serialize(content), now));
            await _db.SaveChangesAsync(cancellationToken);
            return AppEmailResultDto.Queued;
        }, cancellationToken);
    }
}
