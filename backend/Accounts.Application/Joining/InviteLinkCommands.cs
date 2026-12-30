using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Application.Invitations;
using Accounts.Application.Workspaces;
using Accounts.Domain.Common;
using Accounts.Domain.Invitations;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Joining;

/// <summary>
/// A Team's invite links, newest first (the newest 100). Owners and Admins. Revoked links only with
/// <see cref="IncludeRevoked"/>.
/// </summary>
public sealed record ListInviteLinksQuery(string AccountId, string WorkspaceRef, bool IncludeRevoked = false)
    : IRequest<IReadOnlyList<InviteLinkDto>>;

/// <summary>
/// Creates an invite link (Owners and Admins of a Team) for Members or Viewers, valid for
/// <see cref="ExpiresInDays"/> days (1 to 30) and <see cref="MaxUses"/> people (1 to 400).
/// </summary>
public sealed record CreateInviteLinkCommand(
    string AccountId, string WorkspaceRef, WorkspaceRole Role, int ExpiresInDays, int MaxUses) : IRequest<CreatedInviteLinkDto>;

/// <summary>
/// Gives an invite link a new address (the old one stops working), a new expiry and a fresh use count. Owners and
/// Admins; revoked links can't be renewed.
/// </summary>
public sealed record RenewInviteLinkCommand(
    string AccountId, string WorkspaceRef, string LinkId, int ExpiresInDays, int MaxUses) : IRequest<CreatedInviteLinkDto>;

/// <summary>Revokes an invite link for good. Owners and Admins.</summary>
public sealed record RevokeInviteLinkCommand(string AccountId, string WorkspaceRef, string LinkId) : IRequest;

/// <summary>What an invite link is for, shown on the join page (anonymous: the token is the secret).</summary>
public sealed record PreviewInviteLinkQuery(string Token) : IRequest<InviteLinkPreviewDto>;

/// <summary>
/// Joins the link's Team with its role. Needs a signed-in account with a verified email, a link that is neither
/// revoked, expired nor used up, and room in the Team. Joining a Team you're already in returns it and uses nothing.
/// </summary>
public sealed record JoinByInviteLinkCommand(string AccountId, string Token) : IRequest<WorkspaceDto>;

public sealed class ListInviteLinksQueryValidator : AbstractValidator<ListInviteLinksQuery>
{
    public ListInviteLinksQueryValidator() => RuleFor(q => q.WorkspaceRef).NotEmpty().MaximumLength(64);
}

public sealed class CreateInviteLinkCommandValidator : AbstractValidator<CreateInviteLinkCommand>
{
    public CreateInviteLinkCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.Role).IsInEnum();
    }
}

public sealed class RenewInviteLinkCommandValidator : AbstractValidator<RenewInviteLinkCommand>
{
    public RenewInviteLinkCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.LinkId).NotEmpty().MaximumLength(64);
    }
}

public sealed class RevokeInviteLinkCommandValidator : AbstractValidator<RevokeInviteLinkCommand>
{
    public RevokeInviteLinkCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.LinkId).NotEmpty().MaximumLength(64);
    }
}

public sealed class PreviewInviteLinkQueryValidator : AbstractValidator<PreviewInviteLinkQuery>
{
    public PreviewInviteLinkQueryValidator() => RuleFor(q => q.Token).NotEmpty().MaximumLength(256);
}

public sealed class JoinByInviteLinkCommandValidator : AbstractValidator<JoinByInviteLinkCommand>
{
    public JoinByInviteLinkCommandValidator() => RuleFor(c => c.Token).NotEmpty().MaximumLength(256);
}

public sealed class InviteLinkHandlers :
    IRequestHandler<ListInviteLinksQuery, IReadOnlyList<InviteLinkDto>>,
    IRequestHandler<CreateInviteLinkCommand, CreatedInviteLinkDto>,
    IRequestHandler<RenewInviteLinkCommand, CreatedInviteLinkDto>,
    IRequestHandler<RevokeInviteLinkCommand>,
    IRequestHandler<PreviewInviteLinkQuery, InviteLinkPreviewDto>,
    IRequestHandler<JoinByInviteLinkCommand, WorkspaceDto>
{
    private readonly IAccountsDbContext _db;
    private readonly EntitlementService _entitlements;
    private readonly AppOptions _app;
    private readonly TimeProvider _time;

    public InviteLinkHandlers(
        IAccountsDbContext db, EntitlementService entitlements, IOptions<AppOptions> app, TimeProvider time)
    {
        _db = db;
        _entitlements = entitlements;
        _app = app.Value;
        _time = time;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task<IReadOnlyList<InviteLinkDto>> Handle(ListInviteLinksQuery request, CancellationToken cancellationToken)
    {
        var now = Now;
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        workspace.RequireManager(request.AccountId);

        var query = _db.InviteLinks.AsNoTracking().Where(l => l.WorkspaceId == workspace.Id);
        if (!request.IncludeRevoked)
            query = query.Where(l => l.RevokedAt == null);
        var links = await query.OrderByDescending(l => l.CreatedAt).Take(100).ToListAsync(cancellationToken);
        var names = await NamesAsync(links.Select(l => l.CreatedByAccountId), cancellationToken);
        return links.Select(l => InviteLinkDto.From(l, names.GetValueOrDefault(l.CreatedByAccountId, ""), now)).ToList();
    }

    public Task<CreatedInviteLinkDto> Handle(CreateInviteLinkCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var now = Now;
            var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
            var active = await CountActiveAsync(workspace.Id, null, now, cancellationToken);
            var (token, hash) = InvitationTokens.Create();
            var link = workspace.CreateInviteLink(
                request.AccountId, request.Role, request.ExpiresInDays, request.MaxUses, active, hash, now);
            _db.InviteLinks.Add(link);
            await _db.SaveChangesAsync(cancellationToken);
            return await CreatedAsync(link, token, now, cancellationToken);
        }, cancellationToken);

    public Task<CreatedInviteLinkDto> Handle(RenewInviteLinkCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var now = Now;
            var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
            var link = await FindAsync(workspace, request.AccountId, request.LinkId, cancellationToken);
            var active = await CountActiveAsync(workspace.Id, link.Id, now, cancellationToken);
            var (token, hash) = InvitationTokens.Create();
            workspace.RenewInviteLink(request.AccountId, link, request.ExpiresInDays, request.MaxUses, active, hash, now);
            await _db.SaveChangesAsync(cancellationToken);
            return await CreatedAsync(link, token, now, cancellationToken);
        }, cancellationToken);

    public Task Handle(RevokeInviteLinkCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
            var link = await FindAsync(workspace, request.AccountId, request.LinkId, cancellationToken);
            workspace.RevokeInviteLink(request.AccountId, link, Now);
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);

    public async Task<InviteLinkPreviewDto> Handle(PreviewInviteLinkQuery request, CancellationToken cancellationToken)
    {
        var hash = InvitationTokens.Hash(request.Token);
        var link = await _db.InviteLinks.AsNoTracking().FirstOrDefaultAsync(l => l.TokenHash == hash, cancellationToken)
            ?? throw NotFound();
        var workspace = await _db.Workspaces.AsNoTracking()
            .Where(w => w.Id == link.WorkspaceId && w.DeletedAt == null)
            .Select(w => new { w.Name, MemberCount = _db.Members.Count(m => m.WorkspaceId == w.Id) })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw NotFound();
        var creator = await _db.Accounts.AsNoTracking()
            .Where(a => a.Id == link.CreatedByAccountId && a.DeletedAt == null)
            .Select(a => a.Name).FirstOrDefaultAsync(cancellationToken);
        return new InviteLinkPreviewDto(
            workspace.Name, link.Role, creator ?? string.Empty, workspace.MemberCount, link.StatusAt(Now), link.ExpiresAt);
    }

    public Task<WorkspaceDto> Handle(JoinByInviteLinkCommand request, CancellationToken cancellationToken) =>
        _db.RetryTransactionAsync(async (_, ct) =>
        {
            await _db.LockLiveAccountAsync(request.AccountId, ct);
            var hash = InvitationTokens.Hash(request.Token);
            var account = await _db.Accounts.FirstOrDefaultAsync(a => a.Id == request.AccountId, ct)
                ?? throw DomainException.NotFound("account-not-found", "Account not found.");
            // Read the workspace version before loading the link. A concurrent renewal or revocation will
            // then either be visible on the link or conflict with the membership change and force a retry.
            var workspace = await _db.Workspaces.Include(w => w.Members)
                .FirstOrDefaultAsync(w => w.DeletedAt == null &&
                    _db.InviteLinks.Any(l => l.WorkspaceId == w.Id && l.TokenHash == hash), ct)
                ?? throw NotFound();
            var link = await _db.InviteLinks.FirstOrDefaultAsync(l => l.WorkspaceId == workspace.Id && l.TokenHash == hash, ct)
                ?? throw NotFound();

            if (workspace.FindMember(account.Id) is not null)
                return WorkspaceDto.From(workspace, account.Id);

            var entitlements = await _entitlements.ForAsync(workspace, ct);
            await _db.EnsureRoomForWorkspaceAsync(account.Id, ct);
            workspace.JoinByInviteLink(account, link, entitlements.Caps, Now);
            await _db.SaveChangesAsync(ct);
            return WorkspaceDto.From(workspace, account.Id);
        }, cancellationToken);

    internal static DomainException NotFound() =>
        DomainException.NotFound("invite-link-not-found", "This invite link isn't valid.");

    private async Task<InviteLink> FindAsync(
        Workspace workspace, string accountId, string linkId, CancellationToken cancellationToken)
    {
        // Members and Viewers learn nothing about links, not even whether one exists.
        workspace.RequireManager(accountId);
        var id = (linkId ?? string.Empty).Trim().ToLowerInvariant();
        return await _db.InviteLinks.FirstOrDefaultAsync(l => l.Id == id && l.WorkspaceId == workspace.Id, cancellationToken)
            ?? throw DomainException.NotFound("invite-link-not-found", "Invite link not found.");
    }

    /// <summary>The Team's active links (not revoked, expired or used up), but <paramref name="exceptId"/>.</summary>
    private Task<int> CountActiveAsync(string workspaceId, string? exceptId, DateTime now, CancellationToken cancellationToken)
    {
        var active = _db.InviteLinks.Where(l => l.WorkspaceId == workspaceId && l.RevokedAt == null &&
                                                l.ExpiresAt > now && l.UseCount < l.MaxUses);
        if (exceptId is not null)
            active = active.Where(l => l.Id != exceptId);
        return active.CountAsync(cancellationToken);
    }

    private async Task<CreatedInviteLinkDto> CreatedAsync(InviteLink link, string token, DateTime now, CancellationToken cancellationToken)
    {
        var names = await NamesAsync([link.CreatedByAccountId], cancellationToken);
        return new CreatedInviteLinkDto(
            InviteLinkDto.From(link, names.GetValueOrDefault(link.CreatedByAccountId, ""), now),
            _app.BuildUrl($"/join/{Uri.EscapeDataString(token)}"));
    }

    private Task<Dictionary<string, string>> NamesAsync(IEnumerable<string> accountIds, CancellationToken cancellationToken)
    {
        var ids = accountIds.Distinct().ToList();
        return _db.Accounts.AsNoTracking()
            .Where(a => ids.Contains(a.Id) && a.DeletedAt == null)
            .ToDictionaryAsync(a => a.Id, a => a.Name, cancellationToken);
    }
}
