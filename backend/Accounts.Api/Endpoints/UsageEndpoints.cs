using UsageRequest = Jagveer.Platform.Contracts.Accounts.UsageRequest;
using Accounts.Api.Auth;
using Accounts.Application.Usage;
using Accounts.Domain.Common;
using MediatR;

namespace Accounts.Api.Endpoints;

public sealed record CommitRequest(decimal Quantity);

public sealed record ExtendRequest(int Minutes);

public sealed record ReservationResponse(string ReservationId, DateTime ExpiresAt);

public sealed record CommitResponse(string ChargedUsd);

/// <summary>
/// The usage ledger API for the products (saas-design.md 12.13), <c>/v1/usage</c>. Callers authenticate with their
/// service client (<see cref="AppClients"/>) and only report for their own app.
/// </summary>
public static class UsageEndpoints
{
    public static void MapUsageEndpoints(this IEndpointRouteBuilder app)
    {
        var usage = app.MapGroup("/v1/usage")
            .RequireAuthorization(AuthenticationSetup.AppServicePolicy)
            .WithTags("Usage API");

        usage.MapPost("/reservations", async (UsageRequest body, HttpContext http, AppClients clients, IMediator mediator, CancellationToken ct) =>
        {
            // Naming the app in the request is optional here.
            var product = string.IsNullOrWhiteSpace(body.Product) ? clients.Product(http.User) : clients.Product(http.User, body.Product);
            var result = await mediator.Send(new CreateReservationCommand(AuthenticationSetup.ClientId(http.User)!, product, body.WorkspaceId ?? "",
                body.AccountSub ?? "", body.Meter ?? "", body.Quantity, body.IdempotencyKey ?? ""), ct);
            return Results.Created($"/v1/usage/reservations/{result.ReservationId}",
                new ReservationResponse(result.ReservationId, result.ExpiresAt));
        });

        usage.MapPost("/reservations/{id}/commit", async (string id, CommitRequest body, HttpContext http, AppClients clients, IMediator mediator, CancellationToken ct) =>
        {
            var product = clients.Product(http.User);
            var result = await mediator.Send(new CommitReservationCommand(product, id, body.Quantity), ct);
            return new CommitResponse(Money.FormatUsd(result.ChargedMicros));
        });

        usage.MapPost("/reservations/{id}/release", async (string id, HttpContext http, AppClients clients, IMediator mediator, CancellationToken ct) =>
        {
            var product = clients.Product(http.User);
            await mediator.Send(new ReleaseReservationCommand(product, id), ct);
            return Results.NoContent();
        });

        usage.MapPost("/reservations/{id}/extend", async (string id, ExtendRequest body, HttpContext http, AppClients clients, IMediator mediator, CancellationToken ct) =>
        {
            var product = clients.Product(http.User);
            var result = await mediator.Send(new ExtendReservationCommand(product, id, body.Minutes), ct);
            return new ReservationResponse(result.ReservationId, result.ExpiresAt);
        });
    }
}
