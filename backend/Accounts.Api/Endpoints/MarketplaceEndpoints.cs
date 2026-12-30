using AccessRequest = Jagveer.Platform.Contracts.Accounts.CommerceAccessRequest;
using CommerceOffer = Jagveer.Platform.Contracts.Accounts.CommerceOffer;
using OrderList = Accounts.Infrastructure.Commerce.MarketStore.OrderList;
using Accounts.Api.Auth;
using Accounts.Application.Abstractions;
using Accounts.Application.Administration;
using Accounts.Application.Accounts;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Application.ClaimSync;
using Accounts.Application.Commerce;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Application.Usage;
using Accounts.Application.WorkspaceService;
using Accounts.Domain.Common;
using Accounts.Infrastructure.Commerce;
using Accounts.Infrastructure.Stripe;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Api.Endpoints;

public sealed record CreatorEnrollment(string Country);
public sealed record Purchase(string Offer, int Revision, Guid Attempt, string? TermsVersion = null,
    bool Adult = false, string? Country = null);
/// <param name="AccountSub">Whose purchases of the product to name.</param>
public sealed record OwnedRequest(string? AccountSub, string? Product);
public sealed record OrderSupportRequest(string? Reason, string? Message, int Revision);
public sealed record ResolveRefundRequest(string? Reason);
public sealed record ConfirmMovement(string? ProviderId);
/// <param name="Revision">The payment's revision the operator saw; a newer one is refused.</param>
public sealed record DecidePayment(int Revision, string? Reason);

public static class MarketplaceEndpoints
{
    public static void MapMarketplace(this WebApplication app)
    {
        if (!app.Services.GetRequiredService<IOptions<MarketplaceOptions>>().Value.Enabled)
        {
            app.MapGet("/v1/commerce/offers", (string? product, HttpContext http, AppClients clients) =>
            {
                clients.Product(http.User, product);
                return Results.Ok(new { offers = Array.Empty<CommerceOffer>() });
            }).RequireAuthorization(AuthenticationSetup.AppServicePolicy).WithTags("Marketplace");
            return;
        }
        app.MapCreatorListings(app.Services.GetRequiredService<IOptions<MarketplaceOptions>>().Value.CreatorMarketplace);
        var delegated = app.Services.GetRequiredService<IOptions<AdministrationOptions>>().Value.ManageMarketplace;
        var signed = app.MapGroup("/api/marketplace")
            .RequireAuthorization(AuthenticationSetup.AccountUserPolicy)
            .RequireRateLimiting(RateLimits.Writes)
            .WithMetadata(new RequestSizeLimitAttribute(4096))
            .AddEndpointFilter<ProvisionAccountFilter>().AddEndpointFilter(ProviderAnswers).WithTags("Marketplace");
        signed.MapGet("", async (HttpContext http, MarketStore store, IOptions<MarketplaceOptions> settings,
            IOptions<AdmissionOptions> operators, ProductCatalog catalog, IAccountsDbContext db, CancellationToken ct) =>
        {
            var o = settings.Value;
            var sub = http.User.Sub()!;
            var admin = !delegated && operators.Value.IsOperator(sub);
            var enrolled = await store.SellerAsync(sub,ct);
            var approvedSeller = await store.SellerApprovedAsync(http.AccountId(),ct);
            var allowed = catalog.HasInstanceBindings
                ? await InstanceMembership.AdmittedAsync(db, catalog, http.AccountId(), ct)
                : null;
            var creatorOffers = await store.CreatorOffersAsync(sub, ct);
            return Results.Ok(new
            {
                admin, o.PublishableKey, o.AcceptOrders, o.RefundDays, test = !o.Live,
                creatorProgram = await store.CreatorProgramAsync(http.AccountId(),ct),
                creator = enrolled?.StripeId != null && !enrolled.Suspended,
                payoutStatus = await store.CreatorPayoutStatusAsync(enrolled,approvedSeller,ct),
                countries = o.Routes.Where(r => enrolled?.Suspended != true &&
                    (o.CanEnroll(sub,r.CreatorCountry) || approvedSeller && r.CreatorCountry=="US"))
                    .Select(r => r.CreatorCountry).Distinct().Order(),
                offers = o.Offers.Where(kv => store.CanSell(kv.Value) && kv.Value.CreatorSub!=sub &&
                    (allowed == null || allowed.Contains(kv.Value.Product))).Select(kv => new MarketplacePrice(
                        kv.Key, kv.Value.Label, kv.Value.Product, kv.Value.Resource, kv.Value.Kind,
                        kv.Value.Amount, kv.Value.Currency, kv.Value.Revision, o.Fee(kv.Value).Fee(kv.Value.Amount)))
                    .Concat(creatorOffers.Where(q => allowed == null || allowed.Contains(q.Price.Product)).Select(q => q.Price)),
                purchases = await store.OrdersAsync(http.AccountId(), OrderList.Purchases, ct),
                memberships = await store.OrdersAsync(http.AccountId(), OrderList.Memberships, ct),
                sales = await store.OrdersAsync(http.AccountId(), OrderList.Sales, ct)
            });
        });

        signed.MapGet("/purchases", async (string? after, HttpContext http, MarketStore store, CancellationToken ct) =>
            Results.Ok(await store.OrdersAsync(http.AccountId(), OrderList.Purchases, ct, after: after)));

        signed.MapGet("/orders/{id:guid}", async (Guid id, HttpContext http, MarketStore store, CancellationToken ct) =>
            await store.OrdersAsync(http.AccountId(), OrderList.Order, ct, order: id) is var payments && payments.GetArrayLength() == 0
                ? Results.NotFound() : Results.Ok(payments));

        // Stripe's receipt of one payment. Its links end after 30 days, so each look asks for a new one.
        signed.MapGet("/receipts/{receipt}", async (string receipt, HttpContext http, MarketStore store,
            MarketplaceStripe stripe, CancellationToken ct) =>
            await store.ChargeAsync(http.AccountId(), receipt, ct) is { } charge
                ? Results.Ok(new { url = await stripe.Receipt(charge, ct) }) : Results.NotFound());

        signed.MapGet("/statement", async (HttpContext http, MarketStore store, CancellationToken ct) =>
            Results.Ok(await store.StatementAsync(http.AccountId(), ct)));

        if (app.Services.GetRequiredService<IOptions<MarketplaceOptions>>().Value.CreatorMarketplace)
            signed.MapPost("/apply", async (SellerApplication request, HttpContext http, MarketStore store, CancellationToken ct) =>
            {
                http.RequireRecent();
                await store.ApplyToSellAsync(http.AccountId(),request,ct);
                return Results.Ok(new { submitted = true });
            });
        signed.MapPost("/enroll", async (CreatorEnrollment request,HttpContext http, MarketStore store,
            MarketplaceStripe stripe, IOptions<MarketplaceOptions> settings, CancellationToken ct) =>
        {
            http.RequireRecent();
            if (!settings.Value.CanEnroll(http.User.Sub()!, request.Country) &&
                !(request.Country == "US" && await store.SellerApprovedAsync(http.AccountId(),ct)))
                throw DomainException.Forbidden("creator-approval-required","Contact the operator about creator eligibility.");
            await store.EnrollAsync(http.AccountId(),request.Country,stripe,ct);
            return Results.Ok(new { enrolled = true });
        });
        signed.MapPost("/session", async (HttpContext http, MarketStore store,MarketplaceStripe stripe,CancellationToken ct) =>
        {
            var seller = await VerifiedSeller(http,store,ct);
            return Results.Ok(new { clientSecret = await stripe.EmbeddedSession(seller,ct) });
        });
        signed.MapPost("/dashboard", async (HttpContext http,MarketStore store,MarketplaceStripe stripe,CancellationToken ct) =>
            Results.Ok(new { url = await stripe.Dashboard(await VerifiedSeller(http,store,ct),ct) }));
        signed.MapGet("/payouts", async (HttpContext http, MarketStore store,MarketplaceStripe stripe,CancellationToken ct) =>
        {
            var seller = await VerifiedSeller(http,store,ct);
            var response = await stripe.Payouts(seller,ct);
            await store.SavePayouts(seller,response,ct);
            return Results.Ok(response.GetProperty("data").EnumerateArray().Select(p => new
            {
                status = MarketplaceStripe.Text(p,"status"), currency = MarketplaceStripe.Text(p,"currency"),
                amount = p.GetProperty("amount").GetInt64(), arrival = p.GetProperty("arrival_date").GetInt64()
            }).ToArray());
        });
        signed.MapPost("/checkout", Checkout);
        signed.MapPost("/orders/{id:guid}/support", async (Guid id,OrderSupportRequest request,HttpContext http,
            MarketStore store,CancellationToken ct) =>
        {
            await store.RequestSupport(http.AccountId(),id,request.Reason,request.Message,request.Revision,ct);
            return Results.Accepted();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
        signed.MapPost("/orders/{id:guid}/refund-request", async (Guid id,string? receipt,HttpContext http,MarketStore store,CancellationToken ct) =>
            await store.RefundRequest(http.AccountId(),id,receipt,ct) ? Results.Accepted() : Results.NotFound());
        signed.MapPost("/orders/{id:guid}/cancel", async (Guid id,HttpContext http,MarketStore store,
            MarketplaceStripe stripe,CancellationToken ct) =>
        {
            var order = await store.OrderAsync(id,ct);
            if (order?.Subscription == null || order.Closed || order.Buyer != http.AccountId()) return Results.NotFound();
            await stripe.VerifyPlatform(ct);
            await stripe.Cancel(order.Subscription,ct);
            await store.MembershipEndsAsync(order.Buyer,id,ct);
            return Results.Ok(new { cancelAtPeriodEnd = true });
        });
        if (!delegated) MapOperator(signed.MapGroup("/operator").AddEndpointFilter(OperatorOnly));
        app.MapPost("/v1/commerce/access", async (AccessRequest body,HttpContext http,MarketStore store,
            AppClients clients, IAccountsDbContext db, ProductCatalog catalog, CancellationToken ct) =>
        {
            var product = clients.Product(http.User, body.Product);
            if (string.IsNullOrWhiteSpace(body.AccountSub) || body.AccountSub.Length>255 ||
                string.IsNullOrWhiteSpace(body.Resource) || body.Resource.Length>63)
                throw DomainException.Invalid("validation","Account and resource required.");
            if (!await AdmittedAsync(db, catalog, product, body.AccountSub, ct)) return Results.Ok(new { granted = false });
            return Results.Ok(new { granted = await store.AccessAsync(product,body.Resource,body.AccountSub,ct) });
        }).RequireAuthorization(AuthenticationSetup.AppServicePolicy)
            .WithMetadata(new RequestSizeLimitAttribute(4096)).WithTags("Marketplace");
        // What a product shows a person as theirs. It asks for access again before it opens one of them.
        app.MapPost("/v1/commerce/purchases", async (OwnedRequest body, HttpContext http, MarketStore store,
            AppClients clients, IAccountsDbContext db, ProductCatalog catalog, CancellationToken ct) =>
        {
            var product = clients.Product(http.User, body.Product);
            if (string.IsNullOrWhiteSpace(body.AccountSub) || body.AccountSub.Length > 255)
                throw DomainException.Invalid("validation", "Supply a valid account subject.");
            return Results.Ok(new
            {
                resources = await AdmittedAsync(db, catalog, product, body.AccountSub, ct)
                    ? await store.OwnedAsync(product, body.AccountSub, ct) : []
            });
        }).RequireAuthorization(AuthenticationSetup.AppServicePolicy)
            .WithMetadata(new RequestSizeLimitAttribute(4096)).WithTags("Marketplace");
        // What a product shows next to something for sale. It is the same for everyone, so no person is named.
        app.MapGet("/v1/commerce/offers", (string? product, HttpContext http, AppClients clients, MarketStore store,
            IOptions<MarketplaceOptions> settings) =>
        {
            var asked = clients.Product(http.User, product);
            return Results.Ok(new
            {
                offers = settings.Value.Offers.Values
                    .Where(o => o.Product == asked && o.Kind != "tip" && store.CanSell(o))
                    .OrderBy(o => o.Resource, StringComparer.Ordinal).ThenBy(o => Array.IndexOf(Kinds, o.Kind)).ThenBy(o => o.Amount)
                    .Select(o => new CommerceOffer(o.Resource, o.Label, o.Kind, o.Amount, o.Currency)).ToArray()
            });
        }).RequireAuthorization(AuthenticationSetup.AppServicePolicy).WithTags("Marketplace");
    }

    /// <summary>Whether this installation admits the person to the product. Only one with instance bindings leaves anybody out.</summary>
    internal static async Task<bool> AdmittedAsync(IAccountsDbContext db, ProductCatalog catalog, string product, string subject, CancellationToken ct)
    {
        if (!catalog.HasInstanceBindings) return true;
        var account = await db.Accounts.AsNoTracking().Where(a => a.Sub == subject && a.DeletedAt == null)
            .Select(a => a.Id).SingleOrDefaultAsync(ct);
        return account != null && (await InstanceMembership.AdmittedAsync(db, catalog, account, ct)).Contains(product);
    }

    /// <summary>The order in which a product lists what it sells: once, then by the month and the year.</summary>
    private static readonly string[] Kinds = ["sale", "monthly", "yearly"];

    /// <summary>What an operator decides or repairs by hand (docs/marketplace.md). Every change is in the marketplace's audit log.</summary>
    private static void MapOperator(RouteGroupBuilder admin)
    {
        admin.MapGet("", async (HttpContext http, MarketStore store, CancellationToken ct) => Results.Ok(new
        {
            orders = await store.OrdersAsync(http.AccountId(), OrderList.Everyone, ct),
            requests = await store.Audit(ct),
            queue = await store.Queue(ct)
        }));
        admin.MapPost("/payments/{charge}/release", async (string charge, DecidePayment body, HttpContext http,
            MarketStore store, CancellationToken ct) =>
        {
            await store.ReleasePayment(http.AccountId(), charge, body.Revision, Reason(body.Reason), ct);
            return Results.NoContent();
        });
        admin.MapPost("/payments/{charge}/refund", async (string charge, DecidePayment body, HttpContext http,
            MarketStore store, MarketplaceStripe stripe, CancellationToken ct) =>
        {
            await store.RefundPayment(http.AccountId(), charge, body.Revision, Reason(body.Reason), stripe, ct);
            return Results.NoContent();
        });
        admin.MapPost("/refund-requests/{reference}/resolve", async (string reference, ResolveRefundRequest body,
            HttpContext http, MarketStore store, CancellationToken ct) =>
            await store.ResolveRefund(http.AccountId(), reference, Reason(body.Reason), ct)
                ? Results.NoContent() : Results.NotFound());
        admin.MapPost("/events/{eventId}/retry", async (string eventId, HttpContext http, MarketStore store, CancellationToken ct) =>
            await store.Requeue(http.AccountId(), eventId, ct) ? Results.Accepted() : Results.NotFound());
        admin.MapPost("/orders/{orderId:guid}/recover", async (Guid orderId, ConfirmMovement body, HttpContext http,
            MarketStore store, MarketplaceStripe stripe, CancellationToken ct) =>
            await store.RecoverCheckout(http.AccountId(), orderId, ProviderId(body), stripe, ct)
                ? Results.Accepted() : Results.NotFound());
        admin.MapPost("/moves/{operation:guid}/confirm", async (Guid operation, ConfirmMovement body, HttpContext http,
            MarketStore store, MarketplaceStripe stripe, CancellationToken ct) =>
            await store.ConfirmMovement(http.AccountId(), operation, ProviderId(body), stripe, ct)
                ? Results.Ok(new { reconciled = true }) : Results.NotFound());
        admin.MapPost("/moves/{operation:guid}/check", async (Guid operation, HttpContext http, MarketStore store,
            MarketplaceStripe stripe, CancellationToken ct) =>
            await store.LookUpMovement(http.AccountId(), operation, stripe, ct) is { } found
                ? Results.Ok(new { found }) : Results.NotFound());
    }

    private static string Reason(string? value) => value?.Trim() is { Length: > 0 and <= 500 } reason
        ? reason : throw DomainException.Invalid("validation", "Give a reason of at most 500 characters.");

    private static string ProviderId(ConfirmMovement body) => body.ProviderId?.Trim() is { Length: > 0 and <= 255 } id
        ? id : throw DomainException.Invalid("validation", "Enter the Stripe ID.");

    private static ValueTask<object?> OperatorOnly(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!http.RequestServices.GetRequiredService<IOptions<AdmissionOptions>>().Value.IsOperator(http.User.Sub()!))
            throw DomainException.Forbidden("operator-required", "Only the people who run this installation can do this.");
        http.RequireRecent();
        return next(context);
    }

    /// <summary>
    /// Stripe answered with something that isn't what we asked for or saved: the caller can only try again later, so it
    /// is a 502 like every other answer Stripe leaves us without.
    /// </summary>
    private static async ValueTask<object?> ProviderAnswers(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException)
        {
            throw new BillingProviderException("Stripe's answer doesn't match this installation's records.", inner: ex);
        }
    }

    private static async Task<IResult> Checkout(Purchase purchase,HttpContext http,MarketStore store, DeliveryCheck delivery,
        IOptions<MarketplaceOptions> settings, IOptions<AppOptions> app, IOptions<StripeOptions> stripeOptions,
        MarketplaceStripe provider, ProductCatalog catalog, IAccountsDbContext db, CancellationToken ct)
    {
        var policy = settings.Value;
        if (!policy.AcceptOrders || purchase.Attempt == Guid.Empty || string.IsNullOrEmpty(purchase.Offer))
            return Results.NotFound();
        MarketStore.CreatorQuote? quote = null;
        if (!policy.Offers.TryGetValue(purchase.Offer, out var offer))
        {
            if (!policy.CreatorMarketplace || !purchase.Offer.StartsWith("listing-", StringComparison.Ordinal))
                return Results.NotFound();
            quote = await store.CreatorCheckoutQuoteAsync(http.User.Sub(), purchase.Offer, ct);
            if (quote == null || quote.Terms.TermsVersion != purchase.TermsVersion) throw ListingRules.Changed();
            if (!purchase.Adult || purchase.Country != "US")
                throw DomainException.Invalid("validation", "Confirm that you are an adult authorized to pay in the US.");
            offer = quote.Offer;
            await ListingRules.RequireOwnerAsync(db, catalog, offer.Product, offer.CreatorSub, quote.Terms.WorkspaceId, ct);
        }
        if (!store.CanSell(offer)) return Results.NotFound();
        if (catalog.HasInstanceBindings && !(await InstanceMembership.AdmittedAsync(db, catalog,
                http.AccountId(), ct)).Contains(offer.Product))
            return Results.NotFound();
        if (offer.Revision != purchase.Revision)
            throw DomainException.Conflict("offer-changed", "This offer changed. Load it again to see the new price.");
        var seller = await store.SellerAsync(offer.CreatorSub,ct);
        var creator = quote == null ? null : quote.Terms with { Adult = purchase.Adult, BuyerCountry = purchase.Country };
        var days = creator?.Policy.HoldDays ?? policy.RefundDays;
        if (seller?.StripeId == null || seller.Suspended || !policy.Permits(seller.Country,offer.Currency,days) ||
            quote != null && quote.Payee != seller.StripeId)
            throw CreatorUnavailable();
        if (seller.OwnerId == http.AccountId())
            throw DomainException.Forbidden("invalid-seller", "Choose an available offer from a different creator.");
        await provider.VerifyPlatform(ct);
        var state = await provider.SellerState(seller.StripeId,ct);
        if (!state.Eligible(policy,seller.Country,offer.Currency,days)) throw CreatorUnavailable();
        if (quote != null) await delivery.RequireAsync(quote, http.User.Sub() ?? throw ListingRules.Changed(), ct);
        var fee = creator == null ? policy.Fee(offer) : new Accounts.Domain.Commerce.FeeSchedule(creator.Policy.BasisPoints, 0);
        var terms = new OrderTerms(offer,new FeeSnapshot(fee.BasisPoints,fee.Minimum),creator?.Policy.RefundDays ?? policy.RefundDays,
            seller.StripeId,seller.Country,policy.InstallationId,policy.Live,app.Value.BuildUrl("marketplace"),
            stripeOptions.Value.AutomaticTax, policy.Routes.Single(r =>
                r.CreatorCountry == seller.Country && r.Currency == offer.Currency).SettlementCurrency, creator);
        var url = await store.StartAsync(purchase.Attempt,http.AccountId(),seller,purchase.Offer,terms,provider,ct);
        return Results.Ok(new { url });
    }

    private static DomainException CreatorUnavailable() =>
        DomainException.Conflict("creator-unavailable", "The creator can't accept payments right now.");

    private static async Task<string> VerifiedSeller(HttpContext http,MarketStore store,CancellationToken ct)
    {
        http.RequireRecent();
        if (await store.SellerAsync(http.User.Sub()!,ct) is not { StripeId: { } id, Suspended:false })
            throw DomainException.Forbidden("creator-required","Finish creator enrollment.");
        return id;
    }
}
