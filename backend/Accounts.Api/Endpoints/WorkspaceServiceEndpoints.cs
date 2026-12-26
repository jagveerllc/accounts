using WorkspaceStatesRequest = Jagveer.Platform.Contracts.Accounts.WorkspaceStatesRequest;
using System.Text.Json;
using Accounts.Api.Auth;
using Accounts.Application.Accounts;
using Accounts.Application.WorkspaceService;
using Accounts.Domain.Common;
using MediatR;

namespace Accounts.Api.Endpoints;

public sealed record CreateAgentRequest(string? Product, string? ActorSub, string? AgentRef, string? Name, string? Handle, string? Role);

public sealed record UpdateAgentRequest(string? Product, string? ActorSub, string? Role, string? Name, string? Handle);

/// <param name="Product">The calling app, also for a setting that every app shares. The account center has none.</param>
public sealed record SetSettingRequest(string? Product, JsonElement Value);

public sealed record AccountSettingsAnswer(IReadOnlyDictionary<string, JsonElement> Settings);

/// <summary>
/// The workspace service API (<c>/v1/workspaces</c>, <c>/v1/accounts</c>), product-generic: a product reads the
/// current state of its workspaces and people (pull, no events) and manages its agents. Callers authenticate with
/// their service client (<see cref="AppClients"/>). Every request names the caller's product, and a product only ever sees
/// and changes its own agents.
/// </summary>
public static class WorkspaceServiceEndpoints
{
    public static void MapWorkspaceServiceEndpoints(this IEndpointRouteBuilder app)
    {
        var service = app.MapGroup("/v1")
            .RequireAuthorization(AuthenticationSetup.AppServicePolicy)
            .WithTags("Workspace service API");
        var agents = service.MapGroup("/workspaces/{workspaceId}/agents");

        service.MapGet("/workspaces/{workspaceId}", (string workspaceId, string? product, HttpContext http,
                AppClients clients, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetWorkspaceStateQuery(clients.Product(http.User, product), workspaceId), ct));

        service.MapPost("/workspaces/state", (WorkspaceStatesRequest body, HttpContext http,
                AppClients clients, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetWorkspaceStatesQuery(clients.Product(http.User, body.Product), body.WorkspaceIds ?? []), ct));

        service.MapGet("/accounts/{sub}/workspaces", (string sub, string? product, HttpContext http,
                AppClients clients, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetAccountWorkspacesQuery(clients.Product(http.User, product), sub), ct));

        // What a person decided for themselves in the calling app, and what every app shares (saas-design.md 12.20).
        service.MapGet("/accounts/{sub}/settings", async (string sub, string? product, HttpContext http,
                AppClients clients, IMediator mediator, CancellationToken ct) =>
            new AccountSettingsAnswer(await mediator.Send(new GetAccountSettingsQuery(sub, clients.Product(http.User, product)), ct)));
        service.MapPut("/accounts/{sub}/settings/{key}", async (string sub, string key, SetSettingRequest body, HttpContext http,
            AppClients clients, IMediator mediator, CancellationToken ct) =>
        {
            await mediator.Send(new SetAccountSettingCommand(sub, clients.Product(http.User, body.Product), key, body.Value), ct);
            return Results.NoContent();
        });

        agents.MapPost("", async (string workspaceId, CreateAgentRequest body, HttpContext http,
            AppClients clients, IMediator mediator, CancellationToken ct) =>
        {
            var product = clients.Product(http.User, body.Product);
            var result = await mediator.Send(new CreateAgentCommand(product, workspaceId, body.ActorSub ?? "",
                body.AgentRef ?? "", body.Name ?? "", body.Handle, body.Role), ct);
            return result.Created
                ? Results.Created($"/v1/workspaces/{Uri.EscapeDataString(workspaceId)}/agents/{result.Change.Agent.AgentId}", result.Change)
                : Results.Ok(result.Change);
        });

        agents.MapPatch("/{agentId}", (string workspaceId, string agentId, UpdateAgentRequest body, HttpContext http,
                AppClients clients, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new UpdateAgentCommand(clients.Product(http.User, body.Product), workspaceId, agentId,
                body.ActorSub ?? "", body.Role, body.Name, body.Handle), ct));

        agents.MapDelete("/{agentId}", async (string workspaceId, string agentId, string? product, string? actorSub,
            HttpContext http, AppClients clients, IMediator mediator, CancellationToken ct) =>
        {
            await mediator.Send(new RemoveAgentCommand(clients.Product(http.User, product), workspaceId, agentId, actorSub), ct);
            return Results.NoContent();
        });
    }
}
