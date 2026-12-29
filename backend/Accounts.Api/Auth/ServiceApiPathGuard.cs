using Microsoft.AspNetCore.Http.Features;

namespace Accounts.Api.Auth;

/// <summary>
/// The cluster-internal paths (the service APIs under <c>/v1</c>, <c>/metrics</c> and <c>/health</c>) answer only requests that asked
/// for them themselves. Kestrel removes dot segments before routing, so <c>/api/../v1/...</c> and
/// <c>/api/%2e%2e/metrics</c> would reach them; a gateway that matches the raw path against the public <c>/api</c>
/// prefix would forward them. Such requests get 404, as if the route didn't exist: the request target as received
/// (<see cref="IHttpRequestFeature.RawTarget"/>) must itself be the internal path or under it. Defence in depth: the
/// service-token checks apply anyway, and none are routed publicly. A server that doesn't report the raw target
/// is refused too (Kestrel always does).
/// </summary>
public static class ServiceApiPathGuard
{
    /// <summary>The paths that only answer requests that name them: never routed publicly.</summary>
    public static readonly IReadOnlyList<string> InternalPaths = ["/v1", "/metrics", "/health", "/internal"];

    public static IApplicationBuilder UseServiceApiPathGuard(this IApplicationBuilder app) => app.Use(InvokeAsync);

    public static Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var internalPath = InternalPaths.FirstOrDefault(p => context.Request.Path.StartsWithSegments(p));
        if (internalPath is null || AsksFor(context.Features.Get<IHttpRequestFeature>()?.RawTarget, internalPath))
            return next(context);

        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ServiceApiPathGuard))
            .LogWarning("Refused a request for {Path} whose request target {RawTarget} isn't under {InternalPath}",
                context.Request.Path, context.Features.Get<IHttpRequestFeature>()?.RawTarget, internalPath);
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }

    /// <summary>The request target's path, as the client sent it, is <c>/v1</c> or under <c>/v1/</c>.</summary>
    public static bool AsksForServiceApi(string? rawTarget) => AsksFor(rawTarget, "/v1");

    /// <summary>
    /// The request target's path, as the client sent it, is <paramref name="internalPath"/> or under it (any case). An
    /// absolute-form target (<c>http://host/v1/...</c>) is judged by its path.
    /// </summary>
    public static bool AsksFor(string? rawTarget, string internalPath)
    {
        if (string.IsNullOrEmpty(rawTarget))
            return false;
        var path = rawTarget.AsSpan();
        var query = path.IndexOf('?');
        if (query >= 0)
            path = path[..query];
        if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var authority = path[(path.IndexOf("://", StringComparison.Ordinal) + 3)..];
            var slash = authority.IndexOf('/');
            path = slash < 0 ? "/" : authority[slash..];
        }
        return path.Equals(internalPath, StringComparison.OrdinalIgnoreCase) ||
               (path.StartsWith(internalPath, StringComparison.OrdinalIgnoreCase) && path.Length > internalPath.Length &&
                path[internalPath.Length] == '/');
    }
}
