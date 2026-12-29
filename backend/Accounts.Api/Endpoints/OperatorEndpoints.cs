using Accounts.Api.Auth;
using Accounts.Application.Abstractions;
using Accounts.Application.Administration;
using Accounts.Application.Catalog;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Accounts.Api.Endpoints;

/// <summary>Called only from the signed-in Account Center group, under its provisioning filter.</summary>
internal static class OperatorEndpoints
{
    public static void MapOperatorEndpoints(this RouteGroupBuilder signedIn)
    {
        signedIn.MapGet("/me/apps", async (HttpContext http, ProductCatalog catalog, IAccountsDbContext db,
            IOptions<AppOptions> app, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            var admitted = await InstanceMembership.AdmittedAsync(db, catalog, http.AccountId(), ct);
            var origins = app.Value.NormalizedReturnUrlOrigins();
            return new
            {
                Instances = catalog.Products.Values.Where(i => admitted.Contains(i.Key)).Select(i =>
                {
                    var url = AppOptions.Link(app.Value.ProductLinks.GetValueOrDefault(i.Key)?.AppUrl);
                    var origin = origins.FirstOrDefault(o => string.Equals(o, url?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
                    return new { Id = i.Key, i.ProductId, i.Name, AppUrl = url, AllowedReturnOrigin = origin };
                }).Where(i => i.AppUrl != null).ToArray()
            };
        });
        signedIn.MapGet("/me/instance-access", (HttpContext http, OperatorAccess access,
            string workspaceId, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            return access.AccessAsync(http.AccountId(), http.User.Sub()!, workspaceId, ct);
        });
        signedIn.MapPost("/me/instance-requests", async (HttpContext http, OperatorAccess access,
            RequestAdmission request, CancellationToken ct) =>
        {
            await access.RequestInstanceAsync(http.AccountId(), http.User.Sub()!, request, ct);
            return Results.Accepted();
        }).WithMetadata(new RequestSizeLimitAttribute(4096)).RequireRateLimiting(RateLimits.Writes);
        var administration = ((IEndpointRouteBuilder)signedIn).ServiceProvider
            .GetRequiredService<IOptions<AdministrationOptions>>().Value;
        if (administration.Enabled && administration.ManageAccess) return;
        var operators = signedIn.MapGroup("/operator").WithTags("Instance administration")
            .AddEndpointFilter((context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "private, no-store";
                context.HttpContext.RequireRecent();
                return next(context);
            });
        operators.MapGet("/instance-requests/{id}", (string id, string? cursor, int? limit, HttpContext http,
            OperatorAccess access, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            return access.PendingInstanceAsync(http.User.Sub()!, id, cursor, limit, ct);
        });
        // The instance operator may only change local admission and role ceilings.
        operators.MapPost("/instance-members", (HttpContext http, OperatorAccess access,
            InstanceMemberDecision request, CancellationToken ct) =>
                access.SetMemberAsync(http.AccountId(), http.User.Sub()!, request, ct))
            .WithMetadata(new RequestSizeLimitAttribute(4096))
            .RequireRateLimiting(RateLimits.Writes);
        var group = operators.MapGroup("")
            .AddEndpointFilter(async (context, next) =>
            {
                var http = context.HttpContext;
                http.Response.Headers.CacheControl = "private, no-store";
                var access = http.RequestServices.GetRequiredService<OperatorAccess>();
                access.RequireOperator(http.User.Sub()!);
                return await next(context);
            });
        group.MapGet("/admissions", (OperatorAccess access, string? cursor, int? limit, CancellationToken ct) =>
            access.PendingAsync(cursor, limit, ct));
        group.MapPost("/admissions", (HttpContext http, OperatorAccess access, AdmissionDecision request,
            CancellationToken ct) => access.AdmitAsync(http.AccountId(), request, ct))
            .WithMetadata(new RequestSizeLimitAttribute(4096))
            .RequireRateLimiting(RateLimits.Writes);
        group.MapPost("/grants", (HttpContext http, OperatorAccess access, ProductDecision request,
            CancellationToken ct) => access.GrantAsync(http.AccountId(), request, ct))
            .WithMetadata(new RequestSizeLimitAttribute(4096))
            .RequireRateLimiting(RateLimits.Writes);
        group.MapGet("/grants/{workspaceId}", (OperatorAccess access, string workspaceId, CancellationToken ct) =>
            access.HistoryAsync(workspaceId, ct));
    }
}
