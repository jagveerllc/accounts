using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;

namespace Accounts.Api.Auth;

/// <summary>
/// Two bearer schemes against the same Keycloak realm:
/// <list type="bullet">
/// <item><see cref="UserScheme"/>: account-center user tokens (<c>aud</c> and <c>azp</c> are the account
/// center's own client, <see cref="SignInOptions.ClientId"/>).</item>
/// <item><see cref="ServiceScheme"/>: the tokens of the apps' service clients (<see cref="AppClients"/>), for <c>/v1</c>.</item>
/// </list>
/// Each policy names its scheme, so a token for one API never authenticates the other. Both accept access tokens only
/// (<c>typ</c> = <see cref="AccessTokenType"/>): Keycloak's ID tokens carry the same <c>aud</c> and <c>azp</c> as the
/// client's access tokens, and the SPA's ID token travels in the logout URL (<c>id_token_hint</c>).
/// </summary>
public static class AuthenticationSetup
{
    public const string UserScheme = "User";
    public const string ServiceScheme = "Service";

    /// <summary>
    /// The <c>typ</c> claim of Keycloak's access tokens. Its ID tokens say <c>ID</c>, refresh tokens <c>Refresh</c>
    /// and logout tokens <c>Logout</c>; none of those may be used as a bearer.
    /// </summary>
    public const string AccessTokenType = "Bearer";

    /// <summary>Policy for the account-center API (<c>/api</c>).</summary>
    public const string AccountUserPolicy = "AccountUser";

    /// <summary>
    /// Policy for the service APIs (<c>/v1</c>): a service client's token. Which app it is, and that it is one of the
    /// catalog's, is for each endpoint to ask (<see cref="AppClients.Product(ClaimsPrincipal)"/>).
    /// </summary>
    public const string AppServicePolicy = "AppService";

    public static IServiceCollection AddAccountsAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SignInOptions>().Bind(configuration.GetSection(SignInOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<SignInOptions>, SignInOptionsValidator>();

        var signIn = configuration.GetSection(SignInOptions.SectionName).Get<SignInOptions>() ?? new SignInOptions();

        services.AddAuthentication(UserScheme)
            .AddJwtBearer(UserScheme, options => Configure(options, signIn, SignInOptions.ClientId, authorizedParty: SignInOptions.ClientId))
            .AddJwtBearer(ServiceScheme, options => Configure(options, signIn, AppClients.Audience, authorizedParty: null));

        services.AddAuthorizationBuilder()
            .AddPolicy(AccountUserPolicy, policy => policy
                .AddAuthenticationSchemes(UserScheme)
                .RequireAuthenticatedUser()
                .RequireClaim("sub"))
            .AddPolicy(AppServicePolicy, policy => policy
                .AddAuthenticationSchemes(ServiceScheme)
                .RequireAuthenticatedUser());

        services.AddSingleton<AppClients>();
        return services;
    }

    /// <param name="authorizedParty">The client the token must have been issued to (<c>azp</c>), or null for any.</param>
    internal static void Configure(JwtBearerOptions options, SignInOptions signIn, string audience, string? authorizedParty)
    {
        options.Authority = signIn.Issuer;
        options.Audience = audience;
        options.TokenValidationParameters.ValidAudiences = [audience];
        options.RequireHttpsMetadata = !signIn.IsLocal;
        if (!string.IsNullOrWhiteSpace(signIn.MetadataAddress))
            options.MetadataAddress = signIn.MetadataAddress;

        // The issuer is the URL the browser uses, even when discovery goes through MetadataAddress.
        var issuer = signIn.Issuer.TrimEnd('/');
        options.TokenValidationParameters.ValidIssuers = [issuer, issuer + "/"];
        options.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(30);

        // Keep JWT claim names (sub, email, azp) instead of WS-* URIs.
        options.MapInboundClaims = false;
        options.TokenValidationParameters.NameClaimType = "name";
        options.TokenValidationParameters.RoleClaimType = "role";

        // After the signature, issuer, audience and lifetime checks: only access tokens, and for the account center
        // only its own client's. A refused token leaves the request anonymous, so it gets 401 like an expired one.
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                if (RefusalReason(context.Principal, authorizedParty) is { } reason)
                    context.Fail(reason);
                return Task.CompletedTask;
            }
        };
    }

    /// <summary>
    /// Why a validated token can't authenticate a request, or null when it can: it isn't an access token (<c>typ</c>
    /// isn't <see cref="AccessTokenType"/>), or it was issued to another client than <paramref name="authorizedParty"/>.
    /// </summary>
    public static string? RefusalReason(ClaimsPrincipal? user, string? authorizedParty)
    {
        var type = user?.FindFirst("typ")?.Value;
        if (!string.Equals(type, AccessTokenType, StringComparison.Ordinal))
            return $"Only access tokens are accepted; this token's typ is {(type is null ? "missing" : $"'{type}'")}.";
        if (authorizedParty is not null && !string.Equals(user!.FindFirst("azp")?.Value, authorizedParty, StringComparison.Ordinal))
            return $"The token was not issued to the {authorizedParty} client.";
        return null;
    }

    /// <summary>The calling client: <c>azp</c>, or <c>client_id</c> on older Keycloak service-account tokens.</summary>
    public static string? ClientId(ClaimsPrincipal user) =>
        user.FindFirst("azp")?.Value ?? user.FindFirst("client_id")?.Value;
}
