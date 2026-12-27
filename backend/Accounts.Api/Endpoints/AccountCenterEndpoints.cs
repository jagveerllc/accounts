using System.Text;
using Accounts.Api.Auth;
using Accounts.Application.Accounts;
using Accounts.Application.Invitations;
using Accounts.Application.Usage;
using Accounts.Application.Workspaces;
using Accounts.Domain.Accounts;
using Accounts.Domain.Workspaces;
using Jagveer.Platform.Contracts.Formats;
using MediatR;

namespace Accounts.Api.Endpoints;

public sealed record CreateTeamRequest(string Name, string? Slug);

public sealed record UpdateWorkspaceRequest(string? Name);

public sealed record TransferOwnershipRequest(string AccountId);

public sealed record ChangeRoleRequest(WorkspaceRole Role);

public sealed record ChangeAgentRequest(string? Role, string? Name);

public sealed record CreateInvitationRequest(string Email, WorkspaceRole Role);

public sealed record InvitationTokenRequest(string Token);

public sealed record GrantCreditRequest(decimal AmountUsd, string? Reason);

public sealed record GrantCreditResponse(string CreditUsd);

public sealed record DeleteAccountRequest(string? Confirmation);

public sealed record UsageAlertPreferencesRequest(IReadOnlyList<int>? IncludedUsage, IReadOnlyList<int>? SpendLimit);

public sealed record NotificationPreferencesRequest(bool? Activity, DigestFrequency? Digest, UsageAlertPreferencesRequest? UsageAlerts);

/// <summary>
/// The account-center API (<c>/api</c>), for the account center SPA with user tokens from the
/// <c>account-center</c> client. Workspaces are addressed by ID (<c>ws_...</c>) or slug. Role checks (saas-design.md 12.4)
/// happen in the domain; non-members get 404.
/// </summary>
public static class AccountCenterEndpoints
{
    public static void MapAccountCenterEndpoints(this RouteGroupBuilder api, bool developmentEndpoints)
    {
        // Anonymous: what an invitation link is for (the token is the secret). POST keeps the token out of URLs and logs.
        api.MapPost("/invitations/preview", (InvitationTokenRequest body, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new PreviewInvitationQuery(body.Token ?? ""), ct))
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.Anonymous)
            .WithTags("Invitations");

        var signedIn = api.MapGroup("")
            .RequireAuthorization(AuthenticationSetup.AccountUserPolicy)
            .AddEndpointFilter<ProvisionAccountFilter>();

        signedIn.MapOperatorEndpoints();
        signedIn.MapModerationEndpoints();
        signedIn.MapOwnBugReportEndpoint();
        signedIn.MapOwnProfileEndpoints();

        signedIn.MapGet("/me", (HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetMeQuery(http.AccountId()), ct)).WithTags("Account");

        // Self-service account deletion (saas-design.md 12.16): what it would do, then the deletion itself.
        signedIn.MapGet("/account/deletion", (HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetAccountDeletionQuery(http.AccountId(), http.User.AuthTime()), ct)).WithTags("Account");
        signedIn.MapPost("/account/delete", async (DeleteAccountRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
            {
                await mediator.Send(new DeleteAccountCommand(http.AccountId(), body.Confirmation ?? "", http.User.AuthTime()), ct);
                return Results.NoContent();
            })
            .RequireRateLimiting(RateLimits.Writes)
            .WithTags("Account");

        // Which usage alerts the person gets (saas-design.md 12.17); membership and security emails can't be turned off.
        signedIn.MapGet("/account/notifications", (HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetNotificationPreferencesQuery(http.AccountId()), ct)).WithTags("Account");
        signedIn.MapPut("/account/notifications", (NotificationPreferencesRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new UpdateNotificationPreferencesCommand(
                    http.AccountId(), body.Activity, body.Digest, body.UsageAlerts?.IncludedUsage, body.UsageAlerts?.SpendLimit), ct))
            .RequireRateLimiting(RateLimits.Writes)
            .WithTags("Account");

        // What the person chose for every app, such as the theme (saas-design.md 12.20): the routes that each app has too.
        signedIn.MapGet("/settings", (HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetAccountSettingsQuery(http.User.Sub()!, Product: null), ct)).WithTags("Account");
        signedIn.MapPut("/settings/{key}", async (string key, SetSettingRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
            {
                await mediator.Send(new SetAccountSettingCommand(http.User.Sub()!, Product: null, key, body.Value), ct);
                return Results.NoContent();
            })
            .RequireRateLimiting(RateLimits.Writes)
            .WithTags("Account");

        // Download your data: everything the control plane keeps about the person, as JSON, streamed.
        signedIn.MapGet("/account/export", async (HttpContext http, IMediator mediator, CancellationToken ct) =>
            {
                var export = await mediator.Send(new ExportAccountDataQuery(http.AccountId()), ct);
                http.Response.Headers.CacheControl = "no-store";
                return Results.Stream(body => export.WriteToAsync(body, ct), "application/json; charset=utf-8", export.FileName);
            })
            .RequireRateLimiting(RateLimits.Exports)
            .WithTags("Account");

        var workspaces = signedIn.MapGroup("/workspaces").WithTags("Workspaces");
        workspaces.MapGet("", (HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new ListWorkspacesQuery(http.AccountId()), ct));
        workspaces.MapPost("", async (CreateTeamRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
        {
            var team = await mediator.Send(new CreateTeamCommand(http.AccountId(), body.Name ?? "", body.Slug), ct);
            return Results.Created($"/api/workspaces/{team.Id}", team);
        }).RequireRateLimiting(RateLimits.Writes);
        workspaces.MapGet("/{workspace}", (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetWorkspaceQuery(http.AccountId(), workspace), ct));
        workspaces.MapPatch("/{workspace}", (string workspace, UpdateWorkspaceRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new UpdateWorkspaceCommand(http.AccountId(), workspace, body.Name ?? ""), ct))
            .RequireRateLimiting(RateLimits.Writes);
        workspaces.MapDelete("/{workspace}", async (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
        {
            http.RequireRecent();
            await mediator.Send(new DeleteWorkspaceCommand(http.AccountId(), workspace), ct);
            return Results.NoContent();
        }).RequireRateLimiting(RateLimits.Writes);
        workspaces.MapPost("/{workspace}/leave", async (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
        {
            await mediator.Send(new LeaveWorkspaceCommand(http.AccountId(), workspace), ct);
            return Results.NoContent();
        }).RequireRateLimiting(RateLimits.Writes);
        workspaces.MapPost("/{workspace}/transfer-ownership", (string workspace, TransferOwnershipRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
        {
            http.RequireRecent();
            return mediator.Send(new TransferOwnershipCommand(http.AccountId(), workspace, body.AccountId ?? ""), ct);
        }).RequireRateLimiting(RateLimits.Writes);

        workspaces.MapGet("/{workspace}/members", (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new ListMembersQuery(http.AccountId(), workspace), ct));
        workspaces.MapPatch("/{workspace}/members/{accountId}", (string workspace, string accountId, ChangeRoleRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
        {
            if (body.Role == WorkspaceRole.Owner) http.RequireRecent();
            return mediator.Send(new ChangeMemberRoleCommand(http.AccountId(), workspace, accountId, body.Role), ct);
        }).RequireRateLimiting(RateLimits.Writes);
        workspaces.MapDelete("/{workspace}/members/{accountId}", async (string workspace, string accountId, HttpContext http, IMediator mediator, CancellationToken ct) =>
        {
            await mediator.Send(new RemoveMemberCommand(http.AccountId(), workspace, accountId), ct);
            return Results.NoContent();
        }).RequireRateLimiting(RateLimits.Writes);
        // The products create their agents (the workspace service API, /v1); Owners and Admins change and remove them here too.
        workspaces.MapGet("/{workspace}/agents", (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new ListAgentsQuery(http.AccountId(), workspace), ct));
        workspaces.MapPatch("/{workspace}/agents/{agentId}", (string workspace, string agentId, ChangeAgentRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new ChangeTeamAgentCommand(http.AccountId(), workspace, agentId, body.Role, body.Name), ct))
            .RequireRateLimiting(RateLimits.Writes);
        workspaces.MapDelete("/{workspace}/agents/{agentId}", async (string workspace, string agentId, HttpContext http, IMediator mediator, CancellationToken ct) =>
        {
            await mediator.Send(new RemoveTeamAgentCommand(http.AccountId(), workspace, agentId), ct);
            return Results.NoContent();
        }).RequireRateLimiting(RateLimits.Writes);

        workspaces.MapGet("/{workspace}/invitations", (string workspace, bool? all, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new ListInvitationsQuery(http.AccountId(), workspace, all == true), ct));
        workspaces.MapPost("/{workspace}/invitations", async (string workspace, CreateInvitationRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
        {
            if (body.Role == WorkspaceRole.Owner) http.RequireRecent();
            var created = await mediator.Send(new CreateInvitationCommand(http.AccountId(), workspace, body.Email ?? "", body.Role), ct);
            return Results.Created($"/api/workspaces/{workspace}/invitations/{created.Invitation.Id}", created);
        }).RequireRateLimiting(RateLimits.Writes);
        workspaces.MapPost("/{workspace}/invitations/{invitationId}/resend", (string workspace, string invitationId, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new ResendInvitationCommand(http.AccountId(), workspace, invitationId), ct))
            .RequireRateLimiting(RateLimits.Writes);
        workspaces.MapDelete("/{workspace}/invitations/{invitationId}", async (string workspace, string invitationId, HttpContext http, IMediator mediator, CancellationToken ct) =>
        {
            await mediator.Send(new RevokeInvitationCommand(http.AccountId(), workspace, invitationId), ct);
            return Results.NoContent();
        }).RequireRateLimiting(RateLimits.Writes);

        workspaces.MapGet("/{workspace}/activity", (string workspace, string? cursor, int? limit, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetWorkspaceActivityQuery(http.AccountId(), workspace, cursor, limit), ct));
        workspaces.MapGet("/{workspace}/usage", (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetUsageSummaryQuery(http.AccountId(), workspace), ct)).WithTags("Usage");
        workspaces.MapGet("/{workspace}/usage/breakdown", (string workspace, string? period, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetUsageBreakdownQuery(http.AccountId(), workspace, period), ct)).WithTags("Usage");
        workspaces.MapGet("/{workspace}/usage/export", async (string workspace, string? period, HttpContext http, IMediator mediator, CancellationToken ct) =>
            {
                var export = await mediator.Send(new ExportUsageQuery(http.AccountId(), workspace, period), ct);
                return Results.Stream(async body =>
                {
                    await using var writer = new StreamWriter(body, new UTF8Encoding(false), 16 * 1024);
                    await foreach (var line in export.Lines.WithCancellation(ct))
                        await writer.WriteAsync(line);
                }, Csv.ContentType, export.FileName);
            })
            .RequireRateLimiting(RateLimits.Writes)
            .WithTags("Usage");
        workspaces.MapGet("/{workspace}/entitlements", (string workspace, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetEntitlementsQuery(http.AccountId(), workspace), ct));

        signedIn.MapPost("/invitations/accept", (InvitationTokenRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new AcceptInvitationCommand(http.AccountId(), body.Token ?? ""), ct))
            .RequireRateLimiting(RateLimits.Writes)
            .WithTags("Invitations");

        if (developmentEndpoints)
        {
            // App:Environment=Development only: add credit without payment, to exercise the usage pool.
            workspaces.MapPost("/{workspace}/dev/credit", async (string workspace, GrantCreditRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                    new GrantCreditResponse(await mediator.Send(new GrantCreditCommand(http.AccountId(), workspace, body.AmountUsd, body.Reason), ct)))
                .WithTags("Development");
        }
    }
}
