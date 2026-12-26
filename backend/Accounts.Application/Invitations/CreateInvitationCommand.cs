using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Email;
using Accounts.Application.Entitlements;
using Accounts.Application.Workspaces;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Invitations;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Invitations;

/// <summary>
/// Invites an email address to a Team with a role. Owners and Admins; only Owners invite Owners. Blocked when
/// the workspace is already at its member or seat limit (pending invitations don't count against it).
/// </summary>
public sealed record CreateInvitationCommand(string AccountId, string WorkspaceRef, string Email, WorkspaceRole Role)
    : IRequest<CreatedInvitationDto>;

public sealed class CreateInvitationCommandValidator : AbstractValidator<CreateInvitationCommand>
{
    public CreateInvitationCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.Email).NotEmpty().MaximumLength(Invitation.EmailMaxLength).EmailAddress();
        RuleFor(c => c.Role).IsInEnum();
    }
}

public sealed class CreateInvitationCommandHandler : IRequestHandler<CreateInvitationCommand, CreatedInvitationDto>
{
    private readonly PrivacyHashes _hashes;
    private readonly IAccountsDbContext _db;
    private readonly EntitlementService _entitlements;
    private readonly IEmailSender _email;
    private readonly AppOptions _app;
    private readonly InvitationOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<CreateInvitationCommandHandler> _logger;

    public CreateInvitationCommandHandler(
        PrivacyHashes hashes, IAccountsDbContext db, EntitlementService entitlements, IEmailSender email, IOptions<AppOptions> app,
        IOptions<InvitationOptions> options, TimeProvider time, ILogger<CreateInvitationCommandHandler> logger)
    {
        _hashes = hashes;
        _db = db;
        _entitlements = entitlements;
        _email = email;
        _app = app.Value;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public Task<CreatedInvitationDto> Handle(CreateInvitationCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
            var entitlements = await _entitlements.ForAsync(workspace, cancellationToken);
            workspace.EnsureCanInvite(request.AccountId, request.Role, entitlements.Caps);

            var email = Account.NormalizeEmail(request.Email);
            var memberIds = workspace.Members.Select(m => m.AccountId).ToList();
            if (await _db.Accounts.AnyAsync(a => memberIds.Contains(a.Id) && a.EmailNormalized == email, cancellationToken))
                throw DomainException.Conflict("already-member", $"{request.Email.Trim()} is already a member.");

            var pending = await _db.Invitations
                .Where(i => i.WorkspaceId == workspace.Id && i.EmailNormalized == email &&
                            i.AcceptedAt == null && i.RevokedAt == null && i.ExpiresAt > now)
                .AnyAsync(cancellationToken);
            if (pending)
                throw DomainException.Conflict("invitation-exists",
                    $"{request.Email.Trim()} already has a pending invitation. Resend it, or revoke it to send a new one.");

            var inviter = await _db.InviterAsync(request.AccountId, now, cancellationToken);
            var (token, hash) = InvitationTokens.Create();
            var invitation = Invitation.Create(workspace, request.Email, request.Role, inviter.Id, hash, now, _options.Lifetime);
            workspace.RecordInvitation(WorkspaceActivity.InvitationSent, now, request.AccountId, invitation);
            _db.Invitations.Add(invitation);
            var address = await _db.InvitedAddressForUpdateAsync(_hashes, invitation.Email, now, cancellationToken);
            address.Invite(now);
            await _db.SaveChangesAsync(cancellationToken);

            var (acceptUrl, sent) = await InvitationMail.SendAsync(
                _email, _app, _logger, invitation, address, workspace.Name, inviter, token, cancellationToken);
            return new CreatedInvitationDto(InvitationDto.From(invitation, inviter.Name, now), acceptUrl, sent);
        }, cancellationToken);
}

/// <summary>
/// Sends a pending or expired invitation again with a new link (the old one stops working) that is valid for another
/// <see cref="InvitationOptions.Lifetime"/>. The same rules as inviting apply: Owners and Admins, only Owners for an
/// Owner invitation, room left in the workspace, the address not a member yet and without another pending invitation.
/// </summary>
public sealed record ResendInvitationCommand(string AccountId, string WorkspaceRef, string InvitationId)
    : IRequest<CreatedInvitationDto>;

public sealed class ResendInvitationCommandValidator : AbstractValidator<ResendInvitationCommand>
{
    public ResendInvitationCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.InvitationId).NotEmpty().MaximumLength(64);
    }
}

public sealed class ResendInvitationCommandHandler : IRequestHandler<ResendInvitationCommand, CreatedInvitationDto>
{
    private readonly PrivacyHashes _hashes;
    private readonly IAccountsDbContext _db;
    private readonly EntitlementService _entitlements;
    private readonly IEmailSender _email;
    private readonly AppOptions _app;
    private readonly InvitationOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ResendInvitationCommandHandler> _logger;

    public ResendInvitationCommandHandler(
        PrivacyHashes hashes, IAccountsDbContext db, EntitlementService entitlements, IEmailSender email, IOptions<AppOptions> app,
        IOptions<InvitationOptions> options, TimeProvider time, ILogger<ResendInvitationCommandHandler> logger)
    {
        _hashes = hashes;
        _db = db;
        _entitlements = entitlements;
        _email = email;
        _app = app.Value;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public Task<CreatedInvitationDto> Handle(ResendInvitationCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
            workspace.RequireManager(request.AccountId);

            var invitation = await _db.Invitations
                .FirstOrDefaultAsync(i => i.Id == request.InvitationId.Trim().ToLowerInvariant() && i.WorkspaceId == workspace.Id, cancellationToken)
                ?? throw DomainException.NotFound("invitation-not-found", "Invitation not found.");
            invitation.EnsureRenewable(now);
            var entitlements = await _entitlements.ForAsync(workspace, cancellationToken);
            workspace.EnsureCanInvite(request.AccountId, invitation.Role, entitlements.Caps);

            var memberIds = workspace.Members.Select(m => m.AccountId).ToList();
            if (await _db.Accounts.AnyAsync(a => memberIds.Contains(a.Id) && a.EmailNormalized == invitation.EmailNormalized, cancellationToken))
                throw DomainException.Conflict("already-member", $"{invitation.Email} is already a member.");
            var other = await _db.Invitations
                .AnyAsync(i => i.WorkspaceId == workspace.Id && i.Id != invitation.Id && i.EmailNormalized == invitation.EmailNormalized &&
                               i.AcceptedAt == null && i.RevokedAt == null && i.ExpiresAt > now, cancellationToken);
            if (other)
                throw DomainException.Conflict("invitation-exists", $"{invitation.Email} already has another pending invitation.");

            var inviter = await _db.InviterAsync(request.AccountId, now, cancellationToken);
            var (token, hash) = InvitationTokens.Create();
            invitation.Renew(inviter.Id, hash, now, _options.Lifetime);
            workspace.RecordInvitation(WorkspaceActivity.InvitationResent, now, request.AccountId, invitation);
            var address = await _db.InvitedAddressForUpdateAsync(_hashes, invitation.Email, now, cancellationToken);
            address.Invite(now);
            await _db.SaveChangesAsync(cancellationToken);

            var (acceptUrl, sent) = await InvitationMail.SendAsync(
                _email, _app, _logger, invitation, address, workspace.Name, inviter, token, cancellationToken);
            return new CreatedInvitationDto(InvitationDto.From(invitation, inviter.Name, now), acceptUrl, sent);
        }, cancellationToken);
}

internal static class InvitationMail
{
    /// <summary>
    /// Who sends an invitation, for others to see by name and address: that needs a verified one, and room in the daily limit.
    /// </summary>
    public static async Task<Account> InviterAsync(
        this IAccountsDbContext db, string accountId, DateTime now, CancellationToken cancellationToken)
    {
        var inviter = await db.Accounts.AsNoTracking().FirstAsync(a => a.Id == accountId, cancellationToken);
        if (!inviter.EmailVerified || inviter.Email.Length == 0)
            throw DomainException.Forbidden("email-not-verified", "Verify your email address before you invite someone.");
        await db.EnsureMayInviteAsync(accountId, now, cancellationToken);
        return inviter;
    }

    /// <summary>
    /// Builds an invitation's link and emails it, unless the address wants no invitations; a failed email is logged, not thrown.
    /// </summary>
    public static async Task<(string AcceptUrl, bool Sent)> SendAsync(
        IEmailSender email, AppOptions app, ILogger logger, Invitation invitation, InvitedAddress address, string workspaceName,
        Account inviter, string token, CancellationToken cancellationToken)
    {
        var acceptUrl = app.BuildUrl($"/invitations/accept?token={Uri.EscapeDataString(token)}");
        if (address.IsBlocked)
            return (acceptUrl, false);
        var (unsubscribe, oneClick) = app.UnsubscribeUrls(address);
        try
        {
            await email.SendInvitationAsync(
                new InvitationEmail(invitation.Email, workspaceName, inviter.Name.Length > 0 ? inviter.Name : inviter.Email, inviter.Email,
                    invitation.Role, acceptUrl, invitation.ExpiresAt, unsubscribe, oneClick),
                cancellationToken);
            return (acceptUrl, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not send invitation {InvitationId} for workspace {WorkspaceId}",
                invitation.Id, invitation.WorkspaceId);
            return (acceptUrl, false);
        }
    }
}
