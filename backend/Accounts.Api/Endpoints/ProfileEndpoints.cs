using Accounts.Api.Auth;
using Accounts.Application.Administration;
using Accounts.Domain.Common;
using Microsoft.Extensions.Options;
using Accounts.Application.Profiles;
using Accounts.Domain.Profiles;
using MediatR;

namespace Accounts.Api.Endpoints;

public sealed record KnowProfilesRequest(IReadOnlyList<string>? Ids);

public sealed record EditProfileRequest(string? Name, string? Bio, IReadOnlyList<string>? Links);

public sealed record InvitationPreference(bool? Request);

public sealed record ChangeHandleRequest(string? Handle);

public sealed record SetPictureRequest(byte[]? Data);

public sealed record ClearProfileRequest(IReadOnlyList<ProfilePart>? Parts, IReadOnlyList<string>? Handles, string? Reason);

/// <summary>
/// Handles, profiles, follows and blocks for every app (saas-design.md 12.19): the apps say whom they know, read what changed
/// and pass on follows and blocks (<c>/v1</c>), and people edit profiles in the account center (<c>/api/profiles</c>).
/// </summary>
public static class ProfileEndpoints
{
    public static void MapProfileEndpoints(this IEndpointRouteBuilder app)
    {
        var apps = app.MapGroup("/v1").RequireAuthorization(AuthenticationSetup.AppServicePolicy).WithTags("Profiles");
        apps.MapPost("/profiles", async (KnowProfilesRequest body, HttpContext http, AppClients clients, IMediator mediator, CancellationToken ct) =>
            new { Profiles = await mediator.Send(new KnowProfilesCommand(clients.Product(http.User), body.Ids!), ct) });
        apps.MapGet("/profile-changes", (long? after, int? limit, HttpContext http, AppClients clients, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetProfileChangesQuery(clients.Product(http.User), after ?? 0, limit ?? GetProfileChangesQuery.MaxPageSize), ct));
        apps.MapGet("/pictures/{id}", async (string id, HttpContext http, AppClients clients, IMediator mediator, CancellationToken ct) =>
        {
            var picture = await mediator.Send(new GetPictureQuery(clients.Product(http.User), id), ct);
            http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Bytes(picture, ProfilePicture.Type);
        });
        foreach (var (path, kind) in new[] { ("follows", RelationKind.Follow), ("blocks", RelationKind.Block) })
        {
            foreach (var on in new[] { true, false })
                apps.MapMethods($"/profiles/{{id}}/{path}/{{target}}", [on ? "PUT" : "DELETE"],
                    async (string id, string target, HttpContext http, AppClients clients, IMediator mediator, CancellationToken ct) =>
                    {
                        await mediator.Send(new SetRelationCommand(clients.Product(http.User), id, target, kind, on), ct);
                        return Results.NoContent();
                    });
        }
    }

    /// <summary>Called only from the signed-in Account Center group, under its provisioning filter.</summary>
    public static void MapOwnProfileEndpoints(this RouteGroupBuilder signedIn)
    {
        var profiles = signedIn.MapGroup("/profiles/{id}").WithTags("Profiles");
        profiles.MapGet("", (string id, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetProfileQuery(http.AccountId(), id), ct));
        profiles.MapPut("", (string id, EditProfileRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new EditProfileCommand(http.AccountId(), id, body.Name, body.Bio, body.Links), ct))
            .RequireRateLimiting(RateLimits.Writes);
        profiles.MapPut("/handle", (string id, ChangeHandleRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new ChangeHandleCommand(http.AccountId(), http.User.Sub()!, id, body.Handle ?? ""), ct))
            .RequireRateLimiting(RateLimits.Writes);
        profiles.MapPut("/picture", (string id, SetPictureRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new SetPictureCommand(http.AccountId(), id, body.Data ?? []), ct))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(100_000))
            .RequireRateLimiting(RateLimits.Writes);
        profiles.MapDelete("/picture", (string id, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new SetPictureCommand(http.AccountId(), id, null), ct))
            .RequireRateLimiting(RateLimits.Writes);
        foreach (var list in Enum.GetValues<ProfileList>())
            profiles.MapGet("/" + list.ToString().ToLowerInvariant(),
                (string id, string? cursor, int? limit, HttpContext http, IMediator mediator, CancellationToken ct) =>
                    mediator.Send(new ListProfileLinksQuery(http.AccountId(), id, list, cursor, limit), ct));
        foreach (var (path, kind) in new[] { ("following", RelationKind.Follow), ("blocked", RelationKind.Block) })
            profiles.MapDelete($"/{path}/{{target}}", async (string id, string target, HttpContext http, IMediator mediator, CancellationToken ct) =>
            {
                await mediator.Send(new EndRelationCommand(http.AccountId(), id, target, kind), ct);
                return Results.NoContent();
            }).RequireRateLimiting(RateLimits.Writes);

        signedIn.MapGet("/handles/{handle}", (string handle, string? profileId, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new CheckHandleQuery(http.AccountId(), http.User.Sub()!, handle, profileId), ct))
            .RequireRateLimiting(RateLimits.Directory).WithTags("Profiles");

        if (((IEndpointRouteBuilder)signedIn).ServiceProvider.GetRequiredService<IOptions<AdministrationOptions>>().Value.ManageIdentity)
        {
            signedIn.MapPost("/me/invitation-consent", async (HttpContext http, InvitationPreference body,
                InvitationConsent consent, CancellationToken ct) =>
            {
                http.RequireRecent();
                var requested = body.Request ?? throw DomainException.Invalid("validation", "Choose whether to request invitations.");
                return Results.Ok(new { state = await consent.SetAsync(http.AccountId(), requested, ct) });
            }).RequireRateLimiting(RateLimits.Writes).WithTags("Profiles");
            return;
        }
        var moderation = signedIn.MapGroup("/moderation/profiles/{id}").WithTags("Moderation")
            .AddEndpointFilter((context, next) =>
            {
                if (!HttpMethods.IsGet(context.HttpContext.Request.Method))
                    context.HttpContext.RequireRecent();
                return next(context);
            });
        moderation.MapGet("", (string id, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetProfileForModeratorQuery(http.User.Sub()!, id), ct));
        moderation.MapPost("/clear", (string id, ClearProfileRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new ClearProfileCommand(
                    http.User.Sub()!, http.AccountId(), id, body.Parts ?? [], body.Handles ?? [], body.Reason ?? ""), ct))
            .RequireRateLimiting(RateLimits.Writes);
    }
}
