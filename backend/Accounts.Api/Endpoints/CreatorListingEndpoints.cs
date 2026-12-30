using Accounts.Api.Auth;
using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Commerce;
using Accounts.Application.Entitlements;
using Accounts.Domain.Common;
using Accounts.Infrastructure.Commerce;
using Jagveer.Platform.Contracts.Accounts;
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
        group.MapPost("/quote", async (CommerceQuoteRequest request, HttpContext http, AppClients clients,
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
                if (!await MarketplaceEndpoints.AdmittedAsync(db, catalog, product, subject, ct))
                    return Results.Ok(new CommerceQuote(false, []));
                granted = await store.EntitledAsync(product, request.Resource, subject, ct);
                // Nobody buys their own work. They see its price like everyone else, and no quote is made.
                if (await store.SellsAsync(product, request.Resource, subject, ct))
                    return Results.Ok(await Quote(granted, request with { Product = product, AccountSub = null }, own: true));
            }
            else if (!catalog.Products[product].OpenToAll)
                return Results.Ok(new CommerceQuote(false, []));
            return Results.Ok(await Quote(granted, request with { Product = product }));

            async Task<CommerceQuote> Quote(bool granted, CommerceQuoteRequest asked, bool own = false) =>
                new(granted, (await store.CreatorOffersAsync(asked.AccountSub, ct, asked)).Select(offer => offer.Price).ToList(), own);
        });

        // What was sold stays theirs to see after new sales are closed.
        group.MapPost("/sales", async (CommerceSalesRequest request, HttpContext http, AppClients clients,
            IAccountsDbContext db, ProductCatalog catalog, MarketStore store, CancellationToken ct) =>
        {
            var product = clients.Product(http.User, request.Product);
            ListingRules.Validate(request.Resource, "none");
            if (request.Days is < 1 or > 366) throw DomainException.Invalid("validation", "Ask for 1 to 366 days.");
            var owner = await ListingRules.RequireOwnerAsync(db, catalog, product, request.AccountSub, request.WorkspaceId, ct);
            return Results.Ok(new { sales = await store.SalesAsync(owner, product, request.Resource, request.Days, ct) });
        });

        if (!enabled) return;
        group.MapPost("/listings/status", (CommerceListingRequest request, HttpContext http, AppClients clients,
            IAccountsDbContext db, ProductCatalog catalog, MarketStore store, CancellationToken ct) =>
            Listing(request, false, http, clients, db, catalog, store, ct));

        group.MapPost("/listings", (CommerceListingRequest request, HttpContext http, AppClients clients,
            IAccountsDbContext db, ProductCatalog catalog, MarketStore store, CancellationToken ct) =>
            Listing(request, true, http, clients, db, catalog, store, ct));

        group.MapPost("/listings/withdraw", async (CommerceWithdrawal request, HttpContext http, AppClients clients,
            MarketStore store, CancellationToken ct) =>
        {
            var product = clients.Product(http.User, request.Product);
            await store.WithdrawListingsAsync(product, request.Resource, request.Version, request.Receipt, ct);
            return Results.Ok(new { withdrawn = true });
        });
    }

    private static async Task<IResult> Listing(CommerceListingRequest request, bool write, HttpContext http, AppClients clients,
        IAccountsDbContext db, ProductCatalog catalog, MarketStore store, CancellationToken ct)
    {
        var product = clients.Product(http.User, request.Product);
        var owner = await ListingRules.RequireOwnerAsync(db, catalog, product, request.AccountSub, request.WorkspaceId, ct);
        var view = await store.ListingAsync(owner, request with { Product = product }, write, ct);
        // Another owner's steps are theirs to see. This one can still pause the sale.
        return Results.Ok(write || view.Shared ? view
            : view with { Seller = await store.SellerStepAsync(owner, request.AccountSub, ct) });
    }
}
