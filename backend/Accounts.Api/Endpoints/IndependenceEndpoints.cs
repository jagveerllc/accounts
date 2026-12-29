using Accounts.Application.Workspaces;
using MediatR;

namespace Accounts.Api.Endpoints;

internal static class IndependenceEndpoints
{
    public static void MapIndependence(this RouteGroupBuilder apps) =>
        apps.MapPost("/workspaces/independence", async (CheckIndependence body, ISender sender, CancellationToken ct) =>
            new { Independent = await sender.Send(body, ct) }).WithTags("Workspaces");
}
