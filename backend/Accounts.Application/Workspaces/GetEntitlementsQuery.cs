using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Domain.Common;
using FluentValidation;
using MediatR;

namespace Accounts.Application.Workspaces;

public sealed record ProductEntitlementDto(
    string Product,
    string Name,
    bool Included,
    string? Tier,
    IReadOnlyList<string> Features,
    IReadOnlyDictionary<string, int?> Limits);

public sealed record CountWithLimitDto(int Count, int? Limit);

public sealed record EntitlementsDto(
    string WorkspaceId,
    string UsageTier,
    IReadOnlyList<ProductEntitlementDto> Products,
    CountWithLimitDto Members,
    CountWithLimitDto Seats,
    string IncludedUsageUsd);

/// <summary>What a workspace is entitled to, for the account center (every catalog product, included or not).</summary>
public sealed record GetEntitlementsQuery(string AccountId, string WorkspaceRef) : IRequest<EntitlementsDto>;

public sealed class GetEntitlementsQueryValidator : AbstractValidator<GetEntitlementsQuery>
{
    public GetEntitlementsQueryValidator() => RuleFor(q => q.WorkspaceRef).NotEmpty().MaximumLength(64);
}

public sealed class GetEntitlementsQueryHandler : IRequestHandler<GetEntitlementsQuery, EntitlementsDto>
{
    private readonly IAccountsDbContext _db;
    private readonly EntitlementService _entitlements;
    private readonly ProductCatalog _catalog;

    public GetEntitlementsQueryHandler(IAccountsDbContext db, EntitlementService entitlements, ProductCatalog catalog)
    {
        _db = db;
        _entitlements = entitlements;
        _catalog = catalog;
    }

    public async Task<EntitlementsDto> Handle(GetEntitlementsQuery request, CancellationToken cancellationToken)
    {
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        var entitlements = await _entitlements.ForAsync(workspace, cancellationToken);

        var visible = _catalog.HasInstanceBindings
            ? await InstanceMembership.AdmittedAsync(_db, _catalog, request.AccountId, cancellationToken, workspace.Id)
            : null;
        var products = _catalog.Products.Values.Where(p => visible == null || visible.Contains(p.Key))
            .Select(product => entitlements.Products.TryGetValue(product.Key, out var e)
                ? new ProductEntitlementDto(product.Key, product.Name, true, e.Tier, e.Features, e.Limits)
                : new ProductEntitlementDto(product.Key, product.Name, false, null, [], new Dictionary<string, int?>()))
            .ToList();

        return new EntitlementsDto(
            workspace.Id,
            entitlements.UsageTier,
            products,
            // People and agents both count against the members limit, and Member agents take seats.
            new CountWithLimitDto(workspace.MemberCount, entitlements.Caps.MaxMembers),
            new CountWithLimitDto(workspace.BillableMemberCount, entitlements.Caps.MaxSeats),
            Money.FormatUsd(entitlements.IncludedUsageMicros));
    }
}
