using Accounts.Api.Auth;
using Accounts.Application.Profiles;
using Accounts.Application.BugReports;
using Accounts.Domain.Moderation;
using Jagveer.Platform.Contracts.Accounts;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Accounts.Api.Endpoints;

/// <summary><c>POST /api/bug-reports</c>: what the shared dialog sends, the same to every app.</summary>
/// <param name="Screenshot">Base64 in JSON.</param>
public sealed record BugReportRequest(string? Text, string? Path, string? Window, string? Language, byte[]? Screenshot, string? Log);

/// <summary>
/// "Report a bug" in every app and in the account center (saas-design.md 12.17). It goes to one address of the installation
/// (<c>BugReports:Email</c>).
/// </summary>
public static class BugReportEndpoints
{
    /// <summary>A picture of 500 KB in base64, and the texts.</summary>
    private const int MaxBytes = 1_000_000;

    public static void MapBugReportEndpoints(this IEndpointRouteBuilder app)
    {
        if (app.ServiceProvider.GetRequiredService<IOptions<ProfileSupportOptions>>().Value.LegacyDisabled) return;
        var apps = app.MapGroup("/v1").RequireAuthorization(AuthenticationSetup.AppServicePolicy).WithTags("Bug reports");
        apps.MapGet("/bug-reports", (IOptions<BugReportOptions> options) => new { options.Value.Open });
        apps.MapPost("/bug-reports", async (BugReport body, HttpContext http, AppClients clients, IMediator mediator, CancellationToken ct) =>
        {
            await mediator.Send(new SendBugReportCommand(clients.Product(http.User), body), ct);
            return Results.Accepted();
        }).WithMetadata(new RequestSizeLimitAttribute(MaxBytes));
    }

    /// <summary>Called only from the signed-in Account Center group, under its provisioning filter.</summary>
    public static void MapOwnBugReportEndpoint(this RouteGroupBuilder signedIn)
    {
        if (((IEndpointRouteBuilder)signedIn).ServiceProvider.GetRequiredService<IOptions<ProfileSupportOptions>>().Value.LegacyDisabled) return;
        signedIn.MapPost("/bug-reports", async (BugReportRequest body, HttpContext http, IMediator mediator, CancellationToken ct) =>
            {
                var report = new BugReport(http.User.Sub()!, body.Text?.Trim() ?? "", body.Path ?? "", ConfigEndpoints.AppVersion)
                {
                    Browser = http.Request.Headers.UserAgent.ToString(), Window = body.Window, Language = body.Language,
                    Screenshot = body.Screenshot, Log = body.Log
                };
                await mediator.Send(new SendBugReportCommand(ReportCase.EveryProduct, report), ct);
                return Results.NoContent();
            })
            .WithMetadata(new RequestSizeLimitAttribute(MaxBytes))
            .RequireRateLimiting(RateLimits.Writes)
            .WithTags("Bug reports");
    }
}
