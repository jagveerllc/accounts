using System.Text.Json.Serialization;
using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Administration;
using Accounts.Application.Profiles;
using Accounts.Application.Workspaces;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Accounts;

public sealed record MeDto(
    string Id,
    string Sub,
    string Email,
    bool EmailVerified,
    string Name,
    string? Username,
    IReadOnlyList<WorkspaceDto> Workspaces)
{
    /// <summary>The handle the person chose. Null: they have to, before anything of theirs is public in an app.</summary>
    public string? Handle { get; init; }

    /// <summary>An operator of this installation: the account center shows its controls.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Operator { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AccessDelegated { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InvitationConsent { get; init; }

    /// <summary>An app has to let people in one by one, or this person decides who gets in: the App access page is of use.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AppAccess { get; init; }
}

/// <summary>The signed-in account and its workspaces (Personal first, then by name).</summary>
public sealed record GetMeQuery(string AccountId) : IRequest<MeDto>;

public sealed class GetMeQueryHandler(
    IAccountsDbContext db, IMediator mediator, ProductCatalog catalog, IOptions<AdmissionOptions> admission,
    IOptions<AdministrationOptions> administration, InvitationConsent consent) : IRequestHandler<GetMeQuery, MeDto>
{
    public async Task<MeDto> Handle(GetMeQuery request, CancellationToken cancellationToken)
    {
        var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == request.AccountId, cancellationToken)
            ?? throw DomainException.NotFound("account-not-found", "Account not found.");
        var workspaces = await mediator.Send(new ListWorkspacesQuery(account.Id), cancellationToken);
        return new MeDto(account.Id, account.Sub, account.Email, account.EmailVerified, account.Name, account.Username, workspaces)
        {
            Handle = (await db.CardAsync(workspaces.First(w => w.Kind == WorkspaceKind.Personal).Id, cancellationToken)).Handle,
            Operator = admission.Value.IsOperator(account.Sub),
            AccessDelegated = admission.Value.ManagedAccess,
            InvitationConsent = administration.Value.ManageIdentity && account.EmailVerified
                ? await consent.StateAsync(account.Id, cancellationToken) : null,
            AppAccess = catalog.Products.Values.Any(p =>
                p.CommerceState != "retired" && (!p.OpenToAll || p.Operators.Contains(account.Sub)))
        };
    }
}
