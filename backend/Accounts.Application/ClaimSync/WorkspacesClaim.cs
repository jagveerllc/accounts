using Jagveer.Platform.Contracts.Accounts;
using Jagveer.Platform.Runtime.Workspaces;
using System.Text.Json.Serialization;
using Accounts.Application.Abstractions;
using Accounts.Application.Entitlements;
using Accounts.Application.Workspaces;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.ClaimSync;

/// <summary>One entry of the <c>workspaces</c> claim (saas-design.md 12.6).</summary>
/// <param name="V">The revision of the workspace's shared fields (name, slug, kind, entitlements): strictly growing per workspace.</param>
public sealed record WorkspaceClaim(
    string Id,
    string Slug,
    string Name,
    string Kind,
    string Role,
    long V,
    IReadOnlyDictionary<string, ProductClaim> Products)
    : Jagveer.Platform.Contracts.Accounts.WorkspaceClaim(Id, Slug, Name, Kind, Role, V, Products)
{
    [JsonIgnore]
    public IReadOnlyDictionary<string, string?>? InstanceRoles { get; init; }

    [JsonIgnore]
    public IReadOnlyDictionary<string, DateTime?>? GrantEnds { get; init; }
}

/// <summary>
/// Builds an account's <c>workspaces</c> claim: every workspace it belongs to that isn't deleted, Personal first
/// and then by name, at most <see cref="MaxWorkspaces"/>. Each entry lists only the products the workspace
/// includes. One claim per product is written (<see cref="SerializeFor"/>): the same workspaces, with only that
/// product under <c>products</c> (saas-design.md 12.15), so each product's tokens carry only their own entitlements.
/// </summary>
public sealed class WorkspacesClaimBuilder
{
    /// <summary>At most this many workspaces go in a token (saas-design.md 12.6).</summary>
    public const int MaxWorkspaces = WorkspaceClaims.MaxWorkspaces;

    private readonly IAccountsDbContext _db;
    private readonly EntitlementService _entitlements;

    public WorkspacesClaimBuilder(IAccountsDbContext db, EntitlementService entitlements)
    {
        _db = db;
        _entitlements = entitlements;
    }

    public async Task<IReadOnlyList<WorkspaceClaim>> BuildAsync(string accountId, CancellationToken cancellationToken)
    {
        var memberships = await _db.Members.AsNoTracking()
            .Where(m => m.AccountId == accountId)
            .Join(_db.Workspaces.Where(w => w.DeletedAt == null), m => m.WorkspaceId, w => w.Id,
                (m, w) => new { w.Id, w.Slug, w.Name, w.Kind, m.Role, m.JoinedAt, w.ClaimRevision })
            .ToListAsync(cancellationToken);

        var ordered = WorkspaceDto.InClaimOrder(memberships, m => m.Kind, m => m.Name, m => m.Id)
            .Take(MaxWorkspaces)
            .ToList();
        var ids = ordered.Select(m => m.Id).ToList();
        var products = await _entitlements.ProductsForAsync(ids, cancellationToken);
        var policy = await InstanceMembership.LoadAsync(_db, accountId, ids, cancellationToken);
        return ordered.Select(m => Entry(m.Id, m.Slug, m.Name, m.Kind, m.Role, m.ClaimRevision, products[m.Id]) with
        {
            InstanceRoles = _entitlements.Catalog.Products.Values.ToDictionary(p => p.Key,
                p => policy.Role(p, m.Id, m.Role, m.JoinedAt) is { } role ? Lower(role) : null)
        }).ToList();
    }

    /// <summary>
    /// One claim entry. A Personal workspace has exactly one member whatever the tier says, so its products carry
    /// no <c>members</c> limit (the Free tier's team cap would only confuse the apps).
    /// </summary>
    public static WorkspaceClaim Entry(
        string id, string slug, string name, WorkspaceKind kind, WorkspaceRole role, long revision,
        IReadOnlyDictionary<string, ProductEntitlement> products) =>
        new(id, slug, name, Lower(kind), Lower(role), revision,
            new SortedDictionary<string, ProductClaim>(
                products.ToDictionary(p => p.Key, p => ProductEntry(kind, p.Value)),
                StringComparer.Ordinal))
        {
            GrantEnds = products.Values.Any(p => p.GrantEnds != null)
                ? products.Where(p => p.Value.GrantEnds != null).ToDictionary(p => p.Key, p => p.Value.GrantEnds)
                : null
        };

    /// <summary>One product of a claim entry: its tier, features and the limits that aren't unlimited.</summary>
    public static ProductClaim ProductEntry(WorkspaceKind kind, ProductEntitlement entitlement) =>
        new(entitlement.Tier,
            entitlement.Features,
            new SortedDictionary<string, int>(
                entitlement.Limits
                    .Where(l => l.Value.HasValue)
                    .Where(l => !(kind == WorkspaceKind.Personal && l.Key == EntitlementCalculator.MembersLimit))
                    .ToDictionary(l => l.Key, l => l.Value!.Value),
                StringComparer.Ordinal))
        {
            Unlimited = entitlement.Limits
                .Where(l => l.Value is null && (kind != WorkspaceKind.Personal || l.Key != EntitlementCalculator.MembersLimit))
                .Select(l => l.Key).Order(StringComparer.Ordinal).ToArray()
        };

    /// <summary>The claim with every included product, as compact JSON.</summary>
    public static string Serialize(IReadOnlyList<WorkspaceClaim> claim) => WorkspaceClaims.Serialize(claim);

    /// <summary>
    /// The claim for one product, as compact JSON: every workspace, with only <paramref name="product"/> under
    /// <c>products</c> (empty when the workspace doesn't include it).
    /// </summary>
    public static string SerializeFor(string product, IReadOnlyList<WorkspaceClaim> claim) =>
        Serialize(claim.Where(w => w.InstanceRoles == null || w.InstanceRoles.GetValueOrDefault(product) != null)
            .Select(w => w with
        {
            Role = w.InstanceRoles?.GetValueOrDefault(product) ?? w.Role,
            ValidUntil = w.GrantEnds?.GetValueOrDefault(product),
            Products = w.Products.TryGetValue(product, out var entitlement)
                ? new Dictionary<string, ProductClaim> { [product] = entitlement }
                : new Dictionary<string, ProductClaim>()
        }).ToList());

    /// <summary>One claim per product key, for every product in the catalog.</summary>
    public static IReadOnlyDictionary<string, string> SerializeByProduct(
        IEnumerable<string> products, IReadOnlyList<WorkspaceClaim> claim) =>
        products.ToDictionary(product => product, product => SerializeFor(product, claim));

    public static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
}
