using Accounts.Api.Auth;
using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Commerce;
using Accounts.Application.Entitlements;
using Accounts.Domain.Common;
using Accounts.Infrastructure.Commerce;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Api.Endpoints;

public static class CreatorListingEndpoints
{
    public static void MapCreatorListings(this WebApplication app, bool enabled)
    {
        var group = app.MapGroup("/v1/commerce").RequireAuthorization(AuthenticationSetup.AppServicePolicy)
            .WithMetadata(new RequestSizeLimitAttribute(4096)).WithTags("Marketplace");

        // Disabling seller operations leaves the reader in place for existing licenses.
        group.MapPost("/quote", async (QuoteRequest request, HttpContext http, AppClients clients,
            IAccountsDbContext db, ProductCatalog catalog, MarketStore store, CancellationToken ct) =>
        {
            var product = clients.Product(http.User, request.Product);
            ListingRules.Validate(request.Resource, request.Version);
            var subject = request.AccountSub;
            var granted = false;
            if (subject != null)
            {
                if (string.IsNullOrWhiteSpace(subject) || subject.Length > 255)
                    throw DomainException.Invalid("validation", "Supply a valid account subject.");
                if (catalog.HasInstanceBindings)
                {
                    var account = await db.Accounts.AsNoTracking().Where(a => a.Sub == subject && a.DeletedAt == null)
                        .Select(a => a.Id).SingleOrDefaultAsync(ct);
                    if (account == null || !(await InstanceMembership.AdmittedAsync(db, catalog, account, ct)).Contains(product))
                        return Results.Ok(new { granted = false, offers = Array.Empty<MarketplacePrice>() });
                }
                granted = await store.EntitledAsync(product, request.Resource, subject, ct);
                // Nobody buys their own title. They see its price like everyone else, and no quote is made.
                if (await store.SellsAsync(product, request.Resource, subject, ct))
                    return Results.Ok(new { granted, own = true,
                        offers = (await store.CreatorOffersAsync(null, ct, request with { Product = product, AccountSub = null })).Select(o => o.Price) });
            }
            else if (!catalog.Products[product].OpenToAll)
                return Results.Ok(new { granted = false, offers = Array.Empty<MarketplacePrice>() });
            var offers = await store.CreatorOffersAsync(subject, ct, request with { Product = product });
            return Results.Ok(new { granted, offers = offers.Select(o => o.Price) });
        });

        if (!enabled) return;
        group.MapPost("/listings/status", (ListingRequest request, HttpContext http, AppClients clients,
            IAccountsDbContext db, ProductCatalog catalog, MarketStore store, CancellationToken ct) =>
            Listing(request, false, http, clients, db, catalog, store, ct));

        group.MapPost("/listings", (ListingRequest request, HttpContext http, AppClients clients,
            IAccountsDbContext db, ProductCatalog catalog, MarketStore store, CancellationToken ct) =>
            Listing(request, true, http, clients, db, catalog, store, ct));

        group.MapPost("/listings/withdraw", async (WithdrawalRequest request, HttpContext http, AppClients clients,
            MarketStore store, CancellationToken ct) =>
        {
            var product = clients.Product(http.User, request.Product);
            await store.WithdrawListingsAsync(product, request.Resource, request.Version, request.Receipt, ct);
            return Results.Ok(new { withdrawn = true });
        });
    }

    private static async Task<IResult> Listing(ListingRequest request, bool write, HttpContext http, AppClients clients,
        IAccountsDbContext db, ProductCatalog catalog, MarketStore store, CancellationToken ct)
    {
        var product = clients.Product(http.User, request.Product);
        var owner = await ListingRules.RequireOwnerAsync(db, catalog, product, request.AccountSub, request.WorkspaceId, ct);
        var view = await store.ListingAsync(owner, request with { Product = product }, write, ct);
        if (write || view.Shared) return Results.Ok(view);
        // Studio checks status before converting a previously public title to paid access.
        // Keep the pause action available even when this owner needs to update their consent.
        string? issue = null;
        if (!await store.SellerApprovedAsync(owner,ct))
            issue = "Open seller settings to check approval and accept the current agreement and fees.";
        else if (view.State is "approved" or "paused" or "active" &&
                 await store.CreatorPayoutStatusAsync(await store.SellerAsync(request.AccountSub, ct),true,ct) != "ready")
            issue = "Check payout verification in seller settings before publishing.";
        return Results.Ok(view with { PublishIssue = issue });
    }
}
