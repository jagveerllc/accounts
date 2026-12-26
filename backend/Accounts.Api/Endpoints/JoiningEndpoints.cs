using Accounts.Api.Auth;
using Accounts.Application.Joining;
using Accounts.Domain.Workspaces;
using MediatR;

namespace Accounts.Api.Endpoints;

public sealed record AddEmailDomainRequest(string Domain);

/// <param name="ExpiresInDays">1 to 30; default 7.</param>
/// <param name="MaxUses">1 to 400; default 50.</param>
public sealed record InviteLinkRequest(WorkspaceRole? Role, int? ExpiresInDays, int? MaxUses);

public sealed record InviteLinkTokenRequest(string Token);

/// <summary>
/// Joining a Team without an invitation per person (saas-design.md 12.4, "Joining a Team"): the email domains a Team
/// allows and "Teams you can join", and invite links. Part of the account-center API, with its user tokens.
/// </summary>
public static class JoiningEndpoints
{
    public const int DefaultLinkLifetimeDays = 7;
    public const int DefaultLinkMaxUses = 50;

    public static void MapJoiningEndpoints(this RouteGroupBuilder api)
    {
        // Anonymous: what an invite link is for (the token is the secret). POST keeps the token out of URLs and logs.
        api.MapPost("/invite-links/preview", (InviteLinkTokenRequest body, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new PreviewInviteLinkQuery(body.Token ?? ""), ct))
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.Anonymous)
            .WithTags("Joining");

        var signedIn = api.MapGroup("")
            .RequireAuthorization(AuthenticationSetup.AccountUserPolicy)
            .AddEndpointFilter<ProvisionAccountFilter>()
            .WithTags("Joining");

        signedIn.MapPost("/invite-links/join", (InviteLinkTokenRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new JoinByInviteLinkCommand(http.AccountId(), body.Token ?? ""), ct))
            .RequireRateLimiting(RateLimits.Writes);

        signedIn.MapGet("/joinable-teams", (HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new ListJoinableTeamsQuery(http.AccountId()), ct));
        signedIn.MapPost("/joinable-teams/{workspace}/join", (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new JoinTeamByDomainCommand(http.AccountId(), workspace), ct))
            .RequireRateLimiting(RateLimits.Writes);

        var workspaces = signedIn.MapGroup("/workspaces");
        workspaces.MapGet("/{workspace}/email-domains", (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new ListEmailDomainsQuery(http.AccountId(), workspace), ct));
        workspaces.MapPost("/{workspace}/email-domains", async (string workspace, AddEmailDomainRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
            {
                var added = await mediator.Send(new AddEmailDomainCommand(http.AccountId(), workspace, body.Domain ?? ""), ct);
                return Results.Created($"/api/workspaces/{workspace}/email-domains/{added.Domain}", added);
            })
            .RequireRateLimiting(RateLimits.Writes);
        workspaces.MapDelete("/{workspace}/email-domains/{domain}", async (string workspace, string domain, HttpContext http, IMediator mediator, CancellationToken ct) =>
            {
                await mediator.Send(new RemoveEmailDomainCommand(http.AccountId(), workspace, domain), ct);
                return Results.NoContent();
            })
            .RequireRateLimiting(RateLimits.Writes);

        workspaces.MapGet("/{workspace}/invite-links", (string workspace, bool? all, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new ListInviteLinksQuery(http.AccountId(), workspace, all == true), ct));
        workspaces.MapPost("/{workspace}/invite-links", async (string workspace, InviteLinkRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
            {
                var created = await mediator.Send(new CreateInviteLinkCommand(
                    http.AccountId(), workspace, body.Role ?? WorkspaceRole.Member,
                    body.ExpiresInDays ?? DefaultLinkLifetimeDays, body.MaxUses ?? DefaultLinkMaxUses), ct);
                return Results.Created($"/api/workspaces/{workspace}/invite-links/{created.Link.Id}", created);
            })
            .RequireRateLimiting(RateLimits.Writes);
        workspaces.MapPost("/{workspace}/invite-links/{linkId}/renew", (string workspace, string linkId, InviteLinkRequest? body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new RenewInviteLinkCommand(
                    http.AccountId(), workspace, linkId,
                    body?.ExpiresInDays ?? DefaultLinkLifetimeDays, body?.MaxUses ?? DefaultLinkMaxUses), ct))
            .RequireRateLimiting(RateLimits.Writes);
        workspaces.MapDelete("/{workspace}/invite-links/{linkId}", async (string workspace, string linkId, HttpContext http, IMediator mediator, CancellationToken ct) =>
            {
                await mediator.Send(new RevokeInviteLinkCommand(http.AccountId(), workspace, linkId), ct);
                return Results.NoContent();
            })
            .RequireRateLimiting(RateLimits.Writes);
    }
}
