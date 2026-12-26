using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Application.Workspaces;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Joining;

/// <summary>The email domains a Team allows, by domain. Owners and Admins; a Personal workspace has none.</summary>
public sealed record ListEmailDomainsQuery(string AccountId, string WorkspaceRef) : IRequest<IReadOnlyList<EmailDomainDto>>;

/// <summary>
/// Allows an email domain (Owners only): people with a verified email on it can join the Team as Members. The Owner's
/// own verified email must be on the domain, and public email providers are refused (<see cref="Workspace.AllowEmailDomain"/>).
/// </summary>
public sealed record AddEmailDomainCommand(string AccountId, string WorkspaceRef, string Domain) : IRequest<EmailDomainDto>;

/// <summary>Stops allowing an email domain (Owners only). People who joined by it stay members.</summary>
public sealed record RemoveEmailDomainCommand(string AccountId, string WorkspaceRef, string Domain) : IRequest;

/// <summary>
/// The Teams the caller can join because they allow the domain of the caller's verified email, and the caller isn't a
/// member yet; by name. Empty without a verified email.
/// </summary>
public sealed record ListJoinableTeamsQuery(string AccountId) : IRequest<IReadOnlyList<JoinableTeamDto>>;

/// <summary>
/// Joins a Team as a Member because it allows the domain of the caller's verified email. A Team the caller can't join
/// this way is "not found"; joining again returns the workspace.
/// </summary>
public sealed record JoinTeamByDomainCommand(string AccountId, string WorkspaceRef) : IRequest<WorkspaceDto>;

public sealed class ListEmailDomainsQueryValidator : AbstractValidator<ListEmailDomainsQuery>
{
    public ListEmailDomainsQueryValidator() => RuleFor(q => q.WorkspaceRef).NotEmpty().MaximumLength(64);
}

public sealed class AddEmailDomainCommandValidator : AbstractValidator<AddEmailDomainCommand>
{
    public AddEmailDomainCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.Domain).NotEmpty().MaximumLength(EmailDomains.MaxLength + 2);
    }
}

public sealed class RemoveEmailDomainCommandValidator : AbstractValidator<RemoveEmailDomainCommand>
{
    public RemoveEmailDomainCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.Domain).NotEmpty().MaximumLength(EmailDomains.MaxLength + 2);
    }
}

public sealed class JoinTeamByDomainCommandValidator : AbstractValidator<JoinTeamByDomainCommand>
{
    public JoinTeamByDomainCommandValidator() => RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
}

public sealed class EmailDomainHandlers :
    IRequestHandler<ListEmailDomainsQuery, IReadOnlyList<EmailDomainDto>>,
    IRequestHandler<AddEmailDomainCommand, EmailDomainDto>,
    IRequestHandler<RemoveEmailDomainCommand>,
    IRequestHandler<ListJoinableTeamsQuery, IReadOnlyList<JoinableTeamDto>>,
    IRequestHandler<JoinTeamByDomainCommand, WorkspaceDto>
{
    private readonly IAccountsDbContext _db;
    private readonly EntitlementService _entitlements;
    private readonly TimeProvider _time;

    public EmailDomainHandlers(IAccountsDbContext db, EntitlementService entitlements, TimeProvider time)
    {
        _db = db;
        _entitlements = entitlements;
        _time = time;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task<IReadOnlyList<EmailDomainDto>> Handle(ListEmailDomainsQuery request, CancellationToken cancellationToken)
    {
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        workspace.RequireManager(request.AccountId);

        var domains = await _db.AllowedEmailDomains.AsNoTracking()
            .Where(d => d.WorkspaceId == workspace.Id)
            .OrderBy(d => d.Domain)
            .ToListAsync(cancellationToken);
        var adderIds = domains.Select(d => d.AddedByAccountId).Distinct().ToList();
        var names = await _db.Accounts.AsNoTracking()
            .Where(a => adderIds.Contains(a.Id) && a.DeletedAt == null)
            .ToDictionaryAsync(a => a.Id, a => a.Name, cancellationToken);
        return domains.Select(d => new EmailDomainDto(d.Domain, names.GetValueOrDefault(d.AddedByAccountId, ""), d.CreatedAt))
            .ToList();
    }

    public async Task<EmailDomainDto> Handle(AddEmailDomainCommand request, CancellationToken cancellationToken)
    {
        try
        {
            return await _db.RetryOnConflictAsync(async _ =>
            {
                var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
                var actor = await _db.Accounts.FirstAsync(a => a.Id == request.AccountId, cancellationToken);
                var allowed = await _db.AllowedEmailDomains
                    .Where(d => d.WorkspaceId == workspace.Id)
                    .Select(d => d.Domain)
                    .ToListAsync(cancellationToken);
                var domain = workspace.AllowEmailDomain(actor, request.Domain, allowed, Now);
                _db.AllowedEmailDomains.Add(domain);
                await _db.SaveChangesAsync(cancellationToken);
                return new EmailDomainDto(domain.Domain, actor.Name, domain.CreatedAt);
            }, cancellationToken);
        }
        catch (DbUpdateException ex) when (Persistence.IsUniqueViolation(ex))
        {
            throw DomainException.Conflict("email-domain-exists", "The team already allows that domain.");
        }
    }

    public Task Handle(RemoveEmailDomainCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
            var normalized = EmailDomains.Normalize(request.Domain);
            var domain = normalized is null
                ? null
                : await _db.AllowedEmailDomains.FirstOrDefaultAsync(
                    d => d.WorkspaceId == workspace.Id && d.Domain == normalized, cancellationToken);
            workspace.DisallowEmailDomain(request.AccountId, domain, Now);
            _db.AllowedEmailDomains.Remove(domain!);
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);

    public async Task<IReadOnlyList<JoinableTeamDto>> Handle(ListJoinableTeamsQuery request, CancellationToken cancellationToken)
    {
        var account = await _db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == request.AccountId, cancellationToken);
        var domain = account is { EmailVerified: true } ? EmailDomains.Of(account.Email) : null;
        if (domain is null)
            return [];

        var accountId = account!.Id;
        var teams = await (
                from d in _db.AllowedEmailDomains.AsNoTracking()
                join w in _db.Workspaces.AsNoTracking() on d.WorkspaceId equals w.Id
                where d.Domain == domain && w.DeletedAt == null && w.Kind == WorkspaceKind.Team &&
                      !_db.Members.Any(m => m.WorkspaceId == w.Id && m.AccountId == accountId)
                orderby w.Name
                select new { w.Id, w.Slug, w.Name, MemberCount = _db.Members.Count(m => m.WorkspaceId == w.Id) })
            .Take(50)
            .ToListAsync(cancellationToken);
        return WorkspaceDto.InClaimOrder(teams, _ => WorkspaceKind.Team, t => t.Name, t => t.Id)
            .Select(t => new JoinableTeamDto(t.Id, t.Slug, t.Name, t.MemberCount, domain))
            .ToList();
    }

    public Task<WorkspaceDto> Handle(JoinTeamByDomainCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var account = await _db.Accounts.FirstOrDefaultAsync(a => a.Id == request.AccountId, cancellationToken)
                ?? throw DomainException.NotFound("account-not-found", "Account not found.");
            var workspace = await _db.FindActiveAsync(request.WorkspaceRef, cancellationToken)
                ?? throw Workspace.NotFound();
            if (workspace.FindMember(account.Id) is not null)
                return WorkspaceDto.From(workspace, account.Id);

            // Only a Team that allows the domain of the caller's verified email exists for this caller.
            var domain = account.EmailVerified ? EmailDomains.Of(account.Email) : null;
            if (domain is null || workspace.IsPersonal ||
                !await _db.AllowedEmailDomains.AnyAsync(d => d.WorkspaceId == workspace.Id && d.Domain == domain, cancellationToken))
                throw Workspace.NotFound();

            var entitlements = await _entitlements.ForAsync(workspace, cancellationToken);
            await _db.EnsureRoomForWorkspaceAsync(account.Id, cancellationToken);
            workspace.JoinByEmailDomain(account, domain, entitlements.Caps, Now);
            await _db.SaveChangesAsync(cancellationToken);
            return WorkspaceDto.From(workspace, account.Id);
        }, cancellationToken);
}
