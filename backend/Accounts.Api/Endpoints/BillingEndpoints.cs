using Accounts.Api.Auth;
using Accounts.Application.Billing;
using Accounts.Application.Common;
using Accounts.Infrastructure.Stripe;
using MediatR;
using Microsoft.Extensions.Options;

namespace Accounts.Api.Endpoints;

public sealed record CheckoutRequest(string? Product, string? Tier, string? Interval, int? Seats,
    string? LookupKey = null, string? CatalogRevision = null);

public sealed record CreditRequest(string? Pack);

public sealed record OnDemandRequest(bool Enabled, decimal SpendLimitUsd);

/// <summary>
/// Billing in the account center (<c>/api/billing</c>, <c>/api/workspaces/{workspace}/billing</c>) and Stripe's
/// webhook (<c>/api/stripe/webhook</c>, public, signature-verified). Who may do what is in
/// <see cref="BillingRules"/>; docs/api.md lists the endpoints.
/// </summary>
public static class BillingEndpoints
{
    /// <summary>Webhook bodies are small JSON events; anything larger is refused unread.</summary>
    public const int MaxWebhookBytes = 512 * 1024;

    public static void MapBillingEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/stripe/webhook", HandleWebhookAsync)
            .RequireRateLimiting(RateLimits.StripeWebhook)
            .AllowAnonymous()
            .WithTags("Billing")
            .ExcludeFromDescription();

        var signedIn = api.MapGroup("")
            .RequireAuthorization(AuthenticationSetup.AccountUserPolicy)
            .AddEndpointFilter<ProvisionAccountFilter>()
            .WithTags("Billing");

        signedIn.MapGet("/billing/pricing", (HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetPricingQuery(http.AccountId()), ct));

        var billing = signedIn.MapGroup("/workspaces/{workspace}/billing");
        billing.MapGet("", (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetBillingQuery(http.AccountId(), workspace), ct));
        billing.MapGet("/invoices", (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new GetInvoicesQuery(http.AccountId(), workspace), ct))
            .RequireRateLimiting(RateLimits.StripeReads);
        billing.MapGet("/upcoming-invoice", (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new GetUpcomingInvoiceQuery(http.AccountId(), workspace), ct))
            .RequireRateLimiting(RateLimits.StripeReads);
        billing.MapPost("/checkout", (string workspace, CheckoutRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new StartCheckoutCommand(http.AccountId(), workspace, body.Product ?? "", body.Tier ?? "",
                    body.Interval ?? "", body.Seats, body.LookupKey, body.CatalogRevision), ct))
            .RequireRateLimiting(RateLimits.Writes);
        billing.MapPost("/changes/preview", (string workspace, PlanRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new PreviewPlanChangeCommand(http.AccountId(), workspace, body), ct))
            .RequireRateLimiting(RateLimits.Writes);
        billing.MapPost("/changes", (string workspace, PlanRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new ChangePlanCommand(http.AccountId(), workspace, body), ct))
            .RequireRateLimiting(RateLimits.Writes);
        billing.MapDelete("/changes/pending", (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new DiscardPendingChangeCommand(http.AccountId(), workspace), ct))
            .RequireRateLimiting(RateLimits.Writes);
        billing.MapPost("/cancel", (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new SetCancelAtPeriodEndCommand(http.AccountId(), workspace, true), ct))
            .RequireRateLimiting(RateLimits.Writes);
        billing.MapPost("/resume", (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new SetCancelAtPeriodEndCommand(http.AccountId(), workspace, false), ct))
            .RequireRateLimiting(RateLimits.Writes);
        billing.MapPut("/on-demand", (string workspace, OnDemandRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new SetOnDemandCommand(http.AccountId(), workspace, body.Enabled, body.SpendLimitUsd), ct))
            .RequireRateLimiting(RateLimits.Writes);
        billing.MapPost("/credit", (string workspace, CreditRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new BuyCreditCommand(http.AccountId(), workspace, body.Pack ?? ""), ct))
            .RequireRateLimiting(RateLimits.Writes);
        billing.MapPost("/portal", (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new CreatePortalSessionCommand(http.AccountId(), workspace), ct))
            .RequireRateLimiting(RateLimits.Writes);
    }

    /// <summary>
    /// Stripe's webhook: the raw body is verified against <c>Stripe-Signature</c>, then handled once per event ID.
    /// 200 for handled, duplicate and ignored events; 400 for a bad signature; 404 when billing is off; 5xx makes
    /// Stripe retry. Each delivery's outcome is counted for <c>GET /metrics</c>.
    /// </summary>
    private static async Task<IResult> HandleWebhookAsync(
        HttpContext http, StripeEventParser parser, IMediator mediator, IOptions<BillingOptions> options,
        OperationalMetrics metrics, CancellationToken ct)
    {
        if (!options.Value.Enabled)
            return Results.NotFound();
        if (http.Request.ContentLength > MaxWebhookBytes)
        {
            metrics.StripeWebhook("too-large");
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        string payload;
        using (var reader = new StreamReader(http.Request.Body))
        {
            var buffer = new char[MaxWebhookBytes + 1];
            var read = await reader.ReadBlockAsync(buffer, ct);
            if (read > MaxWebhookBytes)
            {
                metrics.StripeWebhook("too-large");
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }
            payload = new string(buffer, 0, read);
        }

        StripeEventInfo stripeEvent;
        try
        {
            stripeEvent = parser.Parse(payload, http.Request.Headers["Stripe-Signature"].ToString());
        }
        catch (StripeSignatureException)
        {
            metrics.StripeWebhook("invalid-signature");
            throw;
        }

        string outcome;
        try
        {
            outcome = await mediator.Send(new HandleStripeEventCommand(stripeEvent), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            metrics.StripeWebhook("failed");
            throw;
        }
        metrics.StripeWebhook(outcome);
        return Results.Ok(new { received = true, outcome });
    }
}
