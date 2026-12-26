using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Profiles;
using Accounts.Application.Usage;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Accounts;

/// <summary>
/// Runs on every authenticated account-center request. A new <c>sub</c> gets an <see cref="Account"/> and its
/// Personal workspace, at a random address until the person picks a handle: nothing public comes from sign-in. An
/// existing account gets its email, verification flag and name refreshed from the token.
/// </summary>
/// <returns>The account ID.</returns>
public sealed record ProvisionAccountCommand(
    string Sub, string? Email, bool EmailVerified, string? Name, string? Username) : IRequest<string>;

public sealed class ProvisionAccountCommandValidator : AbstractValidator<ProvisionAccountCommand>
{
    public ProvisionAccountCommandValidator()
    {
        // Only the subject can make provisioning impossible; long profile fields are truncated by the domain.
        RuleFor(c => c.Sub).NotEmpty().MaximumLength(Account.SubMaxLength)
            .Must(s => s is null || !s.Contains('\0'));
    }
}

public sealed class ProvisionAccountCommandHandler : IRequestHandler<ProvisionAccountCommand, string>
{
    private static readonly TimeSpan SeenRefreshInterval = TimeSpan.FromMinutes(5);

    private readonly IAccountsDbContext _db;
    private readonly TimeProvider _time;

    private readonly Handles _handles;

    private readonly DeletedAccountUsages _usages;

    private readonly AdmissionOptions _admission;

    public ProvisionAccountCommandHandler(
        IAccountsDbContext db, Handles handles, DeletedAccountUsages usages, TimeProvider time, IOptions<AdmissionOptions>? admission = null)
    {
        _db = db;
        _handles = handles;
        _usages = usages;
        _time = time;
        _admission = admission?.Value ?? new();
    }

    public Task<string> Handle(ProvisionAccountCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(_ => ProvisionAsync(request, cancellationToken), cancellationToken);

    private async Task<string> ProvisionAsync(ProvisionAccountCommand request, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var account = await _db.Accounts.FirstOrDefaultAsync(a => a.Sub == request.Sub, cancellationToken);
        if (account is { IsDeleted: true })
            throw DomainException.Forbidden("account-deleted",
                "This account was deleted. Sign out; you can create a new account with the same email.");
        if (account is not null)
        {
            var changed = account.SyncProfile(request.Email, request.EmailVerified, request.Name, request.Username);
            if (changed || now - account.LastSeenAt > SeenRefreshInterval)
            {
                account.MarkSeen(now);
                await _db.SaveChangesAsync(cancellationToken);
            }
            return account.Id;
        }

        // Both first-request and Keycloak event provisioning reach this gate before creating any workspace.
        await _admission.RequireAsync(_db, request.Sub, now, cancellationToken);
        account = Account.Create(request.Sub, request.Email, request.EmailVerified, request.Name, request.Username, now);
        var personal = Workspace.CreatePersonal(account, await _handles.RandomAsync("personal", cancellationToken), now);

        _db.Accounts.Add(account);
        _db.Workspaces.Add(personal);
        await _usages.CarryAsync(account, personal.Id, now, cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        return account.Id;
    }
}
