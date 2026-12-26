using Accounts.Api.Auth;
using Accounts.Application.Email;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using MediatR;

namespace Accounts.Api.Endpoints;

/// <summary><c>POST /v1/emails</c>. <c>Kind</c> is <c>activity</c> or <c>digest</c>.</summary>
public sealed record AppEmailRequest(
    string? Product, string? AccountSub, string? Kind, string? Subject, string? Intro,
    IReadOnlyList<AppEmailItem>? Items, AppEmailAction? Action, string? IdempotencyKey);

/// <summary><c>POST /v1/emails/invitations</c>.</summary>
public sealed record InvitationEmailRequest(
    string? Product, string? FromSub, string? Address, string? Title, string? Url, string? IdempotencyKey);

/// <summary>
/// Email for every app (saas-design.md 12.17). An app hands over what it wants to tell someone and never learns their
/// address: Accounts knows what they want, sends it and tries again when that fails. Any app's service client may call
/// it (<see cref="AuthenticationSetup.AppServicePolicy"/>), for its own app only.
/// </summary>
public static class EmailEndpoints
{
    public static void MapEmailEndpoints(this WebApplication app)
    {
        var service = app.MapGroup("/v1").RequireAuthorization(AuthenticationSetup.AppServicePolicy).WithTags("Email");

        service.MapPost("/emails", async (AppEmailRequest body, HttpContext http, AppClients clients, IMediator mediator, CancellationToken ct) =>
        {
            var product = clients.Product(http.User, body.Product);
            var result = await mediator.Send(new QueueAppEmailCommand(product, body.AccountSub ?? "", Kind(body.Kind),
                new AppEmailContent(body.Subject ?? "", body.Intro, body.Items, body.Action), body.IdempotencyKey ?? ""), ct);
            return Results.Accepted(value: result);
        });

        service.MapPost("/emails/invitations", async (InvitationEmailRequest body, HttpContext http, AppClients clients, IMediator mediator,
            CancellationToken ct) =>
        {
            var product = clients.Product(http.User, body.Product);
            var result = await mediator.Send(new QueueInvitationEmailCommand(product, body.FromSub ?? "", body.Address ?? "",
                body.Title ?? "", body.Url ?? "", body.IdempotencyKey ?? ""), ct);
            return Results.Accepted(value: result);
        });

        service.MapGet("/digests/recipients", (string? product, string? period, string? after, int? limit, HttpContext http,
            AppClients clients, IMediator mediator, CancellationToken ct) =>
        {
            var instance = clients.Product(http.User, product);
            var frequency = period switch
            {
                "daily" => DigestFrequency.Daily,
                "weekly" => DigestFrequency.Weekly,
                _ => DigestFrequency.Off // refused by the validator
            };
            return mediator.Send(new ListDigestRecipientsQuery(
                instance, frequency, after, limit ?? ListDigestRecipientsQueryValidator.MaxPageSize), ct);
        });

        // Anonymous: the link's token is the secret. Mail programs POST a form here (RFC 8058), so no body is read.
        app.MapPost("/api/email/unsubscribe", async (string? token, string? kind, IMediator mediator, CancellationToken ct) =>
            {
                await mediator.Send(new UnsubscribeCommand(token ?? "",
                    kind == "invitation" ? NotificationKind.AppInvitation : Kind(kind)), ct);
                return Results.NoContent();
            })
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.Directory)
            .WithTags("Email");
    }

    private static NotificationKind Kind(string? kind) => kind switch
    {
        "activity" => NotificationKind.AppActivity,
        "digest" => NotificationKind.AppDigest,
        _ => throw DomainException.Invalid("validation", "The kind is activity or digest.")
    };
}
