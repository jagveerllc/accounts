using System.Security.Claims;
using Accounts.Application.Accounts;
using Accounts.Domain.Common;
using MediatR;

namespace Accounts.Api.Auth;

/// <summary>
/// Endpoint filter for the account-center API: makes sure the caller has an <c>Account</c> (and a Personal
/// workspace) and refreshes its profile from the token, then stores the account ID for the endpoint.
/// </summary>
public sealed class ProvisionAccountFilter : IEndpointFilter
{
    private const string AccountIdKey = "accounts.accountId";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var user = http.User;
        var sub = user.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(sub))
            return Results.Unauthorized();

        var mediator = http.RequestServices.GetRequiredService<IMediator>();
        var accountId = await mediator.Send(
            new ProvisionAccountCommand(
                sub,
                user.FindFirst("email")?.Value,
                string.Equals(user.FindFirst("email_verified")?.Value, "true", StringComparison.OrdinalIgnoreCase),
                user.FindFirst("name")?.Value,
                user.FindFirst("preferred_username")?.Value),
            http.RequestAborted);

        http.Items[AccountIdKey] = accountId;
        return await next(context);
    }

    public static string AccountId(HttpContext context) =>
        context.Items[AccountIdKey] as string
        ?? throw new InvalidOperationException("The endpoint is missing ProvisionAccountFilter.");
}

public static class CurrentAccountExtensions
{
    /// <summary>The signed-in account's ID (set by <see cref="ProvisionAccountFilter"/>).</summary>
    public static string AccountId(this HttpContext context) => ProvisionAccountFilter.AccountId(context);

    /// <summary>For what can't be undone, or gives power or money away: the person signed in within the last 15 minutes.</summary>
    public static void RequireRecent(this HttpContext http)
    {
        if (AccountDeletionRules.NeedsRecentSignIn(http.User.AuthTime(), http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow()))
            throw DomainException.Forbidden("sign-in-needed", "Sign in again to continue.");
    }

    public static string? Sub(this ClaimsPrincipal user) => user.FindFirst("sub")?.Value;

    /// <summary>
    /// When the person last signed in (the token's <c>auth_time</c>, seconds since the epoch; Keycloak's <c>basic</c>
    /// scope adds it to access tokens), or null without one.
    /// </summary>
    public static DateTimeOffset? AuthTime(this ClaimsPrincipal user) =>
        long.TryParse(user.FindFirst("auth_time")?.Value, out var seconds) && seconds > 0 &&
        seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
}
