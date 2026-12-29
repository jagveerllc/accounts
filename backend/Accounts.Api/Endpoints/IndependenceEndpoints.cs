using Accounts.Api.Auth;
using Accounts.Application.Workspaces;
using MediatR;

namespace Accounts.Api.Endpoints;

internal static class IndependenceEndpoints
{
    public static void MapIndependence(this RouteGroupBuilder apps) =>
        apps.MapPost("/workspaces/independence", async (CheckIndependence body, HttpContext http,
            AppClients clients, ISender sender, CancellationToken ct) =>
        {
            clients.Product(http.User);
            return new { Independent = await sender.Send(body, ct) };
        }).WithTags("Workspaces");
}
