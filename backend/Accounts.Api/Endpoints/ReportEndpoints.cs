using Accounts.Api.Auth;
using Accounts.Application.Profiles;
using Accounts.Application.Administration;
using Microsoft.Extensions.Options;
using Accounts.Application.Moderation;
using Accounts.Domain.Moderation;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Accounts.Api.Endpoints;

public sealed record SubmitReportRequest(string? Reporter, ReportCategory? Category, string? Reason, ReportedItem? Item, Guid? RequestId = null);

public sealed record DecisionRequest(string? Version, bool? Hidden, string? Reason);

public sealed record AppealRequest(string? Text);

/// <summary>
/// Reports and moderation for every app (saas-design.md 12.18): the apps send reports and read what to hide
/// (<c>/v1/reports</c>, <c>/v1/report-decisions</c>, with the service client that reads the account-deletion feed), and
/// people decide and appeal in the account center (<c>/api/moderation</c>, <c>/api/decisions</c>).
/// </summary>
public static class ReportEndpoints
{
    /// <summary>Four pictures of 300 KB in base64, and the texts.</summary>
    private const int MaxReportBytes = 2 * 1024 * 1024;

    public static void MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        var apps = app.MapGroup("/v1").RequireAuthorization(AuthenticationSetup.AppServicePolicy).WithTags("Reports");
        apps.MapIndependence();
        apps.MapGet("/report-decisions", (long? after, int? limit, HttpContext http, AppClients clients, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetReportDecisionsQuery(clients.Product(http.User), after ?? 0, limit ?? GetReportDecisionsQuery.MaxPageSize), ct));
        var delegated = app.ServiceProvider.GetRequiredService<IOptions<ProfileSupportOptions>>().Value.LegacyDisabled;
        apps.MapPost("/reports", async (SubmitReportRequest body, HttpContext http, AppClients clients, IMediator mediator, CancellationToken ct) =>
        {
            // Products cannot resolve personal and team ownership themselves. Keep only the authenticated
            // profile and agent bridge. No item case or evidence can be written here after migration.
            if (delegated && body.Item?.Kind is not (ReportCase.ProfileKind or ReportCase.AgentKind))
                return Results.NotFound();
            var report = await mediator.Send(
                new SubmitReportCommand(clients.Product(http.User), body.Reporter ?? "", body.Category, body.Reason, body.Item!, body.RequestId), ct);
            return Results.Json(new { report.Id }, statusCode: report.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
        }).WithMetadata(new RequestSizeLimitAttribute(MaxReportBytes));
    }

    /// <summary>Called only from the signed-in Account Center group, under its provisioning filter.</summary>
    public static void MapModerationEndpoints(this RouteGroupBuilder signedIn)
    {
        var services = ((IEndpointRouteBuilder)signedIn).ServiceProvider;
        if (services.GetRequiredService<IOptions<ProfileSupportOptions>>().Value.LegacyDisabled) return;
        var cases = signedIn.MapGroup("/moderation").WithTags("Moderation")
            .AddEndpointFilter((context, next) =>
            {
                if (!HttpMethods.IsGet(context.HttpContext.Request.Method))
                    context.HttpContext.RequireRecent();
                return next(context);
            });
        cases.MapGet("/cases", (bool? closed, string? cursor, int? limit, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new ListCasesQuery(http.User.Sub()!, closed ?? false, cursor, limit), ct));
        cases.MapGet("/cases/{id}", (string id, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new GetCaseQuery(http.User.Sub()!, http.AccountId(), id), ct));
        cases.MapPut("/cases/{id}", (string id, DecisionRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                mediator.Send(new DecideCaseCommand(http.User.Sub()!, http.AccountId(), id, body.Version, body.Hidden, body.Reason ?? ""), ct))
            .RequireRateLimiting(RateLimits.Writes);
        if (!((IEndpointRouteBuilder)signedIn).ServiceProvider.GetRequiredService<IOptions<AdministrationOptions>>().Value.ManageIdentity)
            cases.MapPut("/profiles/{workspaceId}", (string workspaceId, DecisionRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
                    mediator.Send(new DecideProfileCommand(http.User.Sub()!, http.AccountId(), workspaceId, body.Hidden, body.Reason ?? ""), ct))
                .RequireRateLimiting(RateLimits.Writes);

        var decisions = signedIn.MapGroup("/decisions").WithTags("Decisions about your content");
        decisions.MapGet("", (string? cursor, int? limit, HttpContext http, IMediator mediator, CancellationToken ct) =>
            mediator.Send(new ListContentDecisionsQuery(http.AccountId(), cursor, limit), ct));
        decisions.MapPost("/{id:long}/appeal", async (long id, AppealRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
        {
            await mediator.Send(new AppealDecisionCommand(http.AccountId(), id, body.Text ?? ""), ct);
            return Results.NoContent();
        }).RequireRateLimiting(RateLimits.Writes);
    }
}
