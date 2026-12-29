using Jagveer.Platform.Contracts.Accounts;
using Accounts.Api.Auth;
using Accounts.Application.Entitlements;
using Accounts.Application.Catalog;
using Accounts.Domain.Common;

namespace Accounts.Api.Endpoints;

/// <summary>
/// The entitlement API (<c>/v1/entitlements</c>), which Ayrport asks on every check (Ayrport's
/// docs/workspaces.md). Callers authenticate with their service client (<see cref="AppClients"/>); every POST names the
/// caller's product. The caller derives <c>accountSub</c> from a validated user token and <c>workspaceId</c> from its own
/// stored resource, never from a player's request body.
/// </summary>
public static class EntitlementEndpoints
{
    /// <summary>The most workspaces one <c>availability</c> call may ask about.</summary>
    public const int MaxAvailabilityIds = 100;

    public static void MapEntitlementEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v1/entitlements")
            .RequireAuthorization(AuthenticationSetup.AppServicePolicy)
            .WithTags("Entitlement API");

        group.MapPost("/workspaces", async (
            MemberWorkspacesRequest body, HttpContext http, AppClients clients,
            ServingEntitlementService service, CancellationToken ct) =>
        {
            var product = clients.Product(http.User, body.Product);
            return await service.WorkspacesAsync(product, RequireSub(body.AccountSub), ct);
        });

        group.MapPost("/availability", async (
            AvailabilityRequest body, HttpContext http, AppClients clients,
            ServingEntitlementService service, CancellationToken ct) =>
        {
            var product = clients.Product(http.User, body.Product);
            // An ID that isn't a workspace's is answered as unknown (can't serve), not refused: a product checks the
            // IDs it stored, and an error would fail the whole batch closed. Only empty or absurdly long ones are 400.
            if (body.WorkspaceIds is not { Count: > 0 and <= MaxAvailabilityIds } ids ||
                ids.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 128))
                throw DomainException.Invalid("validation", $"Provide 1 to {MaxAvailabilityIds} workspaceIds.");
            return await service.AvailabilityAsync(product, ids.Select(id => id!).ToArray(), ct);
        });

        group.MapPost("/resolve", async (
            ResolveEntitlementRequest body, HttpContext http, AppClients clients, ProductCatalog catalog,
            ServingEntitlementService service, CancellationToken ct) =>
        {
            var product = clients.Product(http.User, body.Product);
            var accountSub = RequireSub(body.AccountSub);
            if (string.IsNullOrWhiteSpace(body.WorkspaceId) || body.WorkspaceId.Length > 128 ||
                catalog.FindProduct(product)?.ServingFeature is not { } capability || body.Capability != capability)
                throw DomainException.Invalid("validation",
                    "A workspaceId, an accountSub and the instance's registered serving capability are required.");
            return await service.ResolveAsync(product, body.WorkspaceId, accountSub, ct);
        });

        group.MapGet("/events", async (
            long? after, int? limit, HttpContext http, AppClients clients,
            ServingLossFeed feed, CancellationToken ct) =>
        {
            var product = clients.Product(http.User);
            if (after is < 0 || limit is < 1 or > ServingLossFeed.MaxPageSize)
                throw DomainException.Invalid("validation",
                    $"after must be 0 or more and limit 1 to {ServingLossFeed.MaxPageSize}.");
            return await feed.ReadAsync(product, after ?? 0, limit ?? ServingLossFeed.MaxPageSize, ct);
        });
    }

    private static string RequireSub(string? accountSub) =>
        string.IsNullOrWhiteSpace(accountSub) || accountSub.Length > 255
            ? throw DomainException.Invalid("validation", "A valid accountSub is required.")
            : accountSub;
}
