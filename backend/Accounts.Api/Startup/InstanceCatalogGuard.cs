using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.ClaimSync;

namespace Accounts.Api.Startup;

internal static class InstanceCatalogGuard
{
    /// <summary>
    /// During a rolling update, block stale grants, charge attempts and service reads once the
    /// catalog worker advances the shared fingerprint. Still accept signed provider events.
    /// </summary>
    public static void UseInstanceCatalogGuard(this WebApplication app)
    {
        if (!app.Services.GetRequiredService<ProductCatalog>().HasInstanceBindings) return;
        var version = app.Services.GetRequiredService<CatalogFingerprint>();
        app.Use(async (http, next) =>
        {
            var path = http.Request.Path;
            if (path != "/api/stripe/webhook" && (path.StartsWithSegments("/api") ||
                    path.StartsWithSegments("/v1") || path.StartsWithSegments("/oauth")) &&
                await version.IsStaleAsync(http.RequestServices.GetRequiredService<IAccountsDbContext>(), http.RequestAborted))
            {
                http.Response.Headers.RetryAfter = "2";
                http.Response.Headers.CacheControl = "no-store";
                await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "The instance catalog is being updated. Please retry.").ExecuteAsync(http);
                return;
            }
            await next(http);
        });
    }
}
