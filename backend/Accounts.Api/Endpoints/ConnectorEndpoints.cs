using System.Text.Json;
using System.Text.Json.Serialization;
using Accounts.Api.Auth;
using Accounts.Application.Connectors;
using Accounts.Application.Entitlements;
using Accounts.Application.Usage;
using Accounts.Application.WorkspaceService;
using Accounts.Domain.Common;
using Accounts.Domain.Connectors;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Accounts.Api.Endpoints;

/// <summary>
/// OAuth for remote MCP clients only. Sign-in, provisioning and membership stay with Accounts.
/// </summary>
public static class ConnectorEndpoints
{
    private sealed record Registration(
        [property: JsonPropertyName("redirect_uris")] string[]? RedirectUris,
        [property: JsonPropertyName("token_endpoint_auth_method")] string? AuthenticationMethod,
        [property: JsonPropertyName("grant_types")] string[]? GrantTypes,
        [property: JsonPropertyName("response_types")] string[]? ResponseTypes);

    public static void MapConnectorEndpoints(this WebApplication app)
    {
        var registry = app.Services.GetRequiredService<ConnectorRegistry>();
        var api = app.MapGroup("/api/oauth").WithTags("Connections");
        var account = api.MapGroup("")
            .RequireAuthorization(AuthenticationSetup.AccountUserPolicy)
            .AddEndpointFilter<ProvisionAccountFilter>();
        account.MapGet("/connections", (ConnectorService service, HttpContext http, CancellationToken ct) =>
            service.ConnectionsAsync(http.AccountId(), ct));
        account.MapDelete("/connections/{id}", async (string id, ConnectorService service, HttpContext http, CancellationToken ct) =>
        {
            await service.DisconnectAsync(http.AccountId(), id, ct);
            return Results.NoContent();
        }).RequireRateLimiting(RateLimits.Writes);

        if (!registry.Enabled)
            return;

        app.MapGet("/.well-known/oauth-authorization-server", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "public, max-age=300";
            return new
            {
                issuer = registry.Issuer,
                authorization_endpoint = $"{registry.Issuer}/api/oauth/authorize",
                authorization_response_iss_parameter_supported = true,
                token_endpoint = $"{registry.Issuer}/api/oauth/token",
                registration_endpoint = $"{registry.Issuer}/api/oauth/register",
                revocation_endpoint = $"{registry.Issuer}/api/oauth/revoke",
                token_endpoint_auth_methods_supported = new[] { "none" },
                revocation_endpoint_auth_methods_supported = new[] { "none" },
                response_types_supported = new[] { "code" },
                response_modes_supported = new[] { "query" },
                grant_types_supported = new[] { "authorization_code", "refresh_token" },
                code_challenge_methods_supported = new[] { "S256" },
                scopes_supported = registry.SupportedScopes
            };
        }).AllowAnonymous().WithTags("Connections").RequireRateLimiting(RateLimits.Anonymous);

        api.MapPost("/register", RegisterAsync).AllowAnonymous().RequireRateLimiting(RateLimits.Assistants);
        api.MapGet("/authorize", AuthorizeAsync).AllowAnonymous().RequireRateLimiting(RateLimits.Anonymous);
        api.MapPost("/token", TokenAsync).AllowAnonymous().RequireRateLimiting(RateLimits.Assistants);
        api.MapPost("/revoke", RevokeAsync).AllowAnonymous().RequireRateLimiting(RateLimits.Assistants);

        // Reading a request also ties it to the person who reads it.
        account.MapGet("/requests/{id}", (string id, HttpContext http, ConnectorService service, CancellationToken ct) =>
            service.PreviewAsync(id, http.AccountId(), ct))
            .RequireRateLimiting(RateLimits.Writes);
        account.MapPost("/requests/{id}", async (string id, ConsentDecision decision, HttpContext http, ConnectorService service, CancellationToken ct) =>
            new { redirectUrl = await service.DecideAsync(id, http.AccountId(), decision, ct) })
            .RequireRateLimiting(RateLimits.Writes);

        app.MapPost("/v1/oauth/introspect", (ConnectorIntrospection request, HttpContext http,
                AppClients clients, ConnectorService service, CancellationToken ct) =>
                service.IntrospectAsync(clients.Product(http.User, request.Product), request, ct))
            .RequireAuthorization(AuthenticationSetup.AppServicePolicy)
            .RequireRateLimiting(RateLimits.Introspection)
            .WithTags("Connections");
    }

    private static IResult Error(string error) => Results.BadRequest(new { error });

    private const int MaxBodyBytes = 16 * 1024;

    private static async ValueTask<bool> BodyFitsAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is long length)
            return length <= MaxBodyBytes;

        // Requests without Content-Length (including chunked HTTP/1.1) must be bounded before
        // either parser runs. Read at most one extra byte, then replay only a complete body.
        var bytes = new byte[MaxBodyBytes + 1];
        var count = await request.Body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: ct);
        if (count > MaxBodyBytes)
            return false;
        request.Body = new MemoryStream(bytes, 0, count, writable: false);
        return true;
    }

    private static async Task<IResult> RegisterAsync(HttpRequest request, ConnectorRegistry registry, ILoggerFactory loggers,
        CancellationToken ct)
    {
        if (!request.HasJsonContentType() || !await BodyFitsAsync(request, ct))
            return Error("invalid_client_metadata");
        Registration? body;
        try
        {
            body = await request.ReadFromJsonAsync<Registration>(ct);
        }
        catch (JsonException)
        {
            return Error("invalid_client_metadata");
        }
        if (body == null || registry.ForRegistration(body.RedirectUris) is not { } client)
        {
            // An assistant that changed its callback only tells the person that it was refused. This says what it asked for.
            loggers.CreateLogger(typeof(ConnectorEndpoints)).LogInformation(
                "Refused to register a client whose callbacks aren't known: {Callbacks}", Addresses(body?.RedirectUris));
            return Error("invalid_redirect_uri");
        }
        // Gemini asks for a secret. The answer says that it is a public client, as RFC 7591 allows.
        if ((body.AuthenticationMethod is not (null or "none") && client.Name != ConnectorRegistry.Gemini) ||
            (body.ResponseTypes != null && body.ResponseTypes is not ["code"]) ||
            (body.GrantTypes != null && (!body.GrantTypes.Contains("authorization_code")
                || body.GrantTypes.Any(g => g is not ("authorization_code" or "refresh_token")))))
            return Error("invalid_client_metadata");
        return Results.Json(new
        {
            client_id = client.Id,
            client_name = client.Name,
            redirect_uris = new[] { client.RedirectUri },
            token_endpoint_auth_method = "none",
            grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" }
        }, statusCode: StatusCodes.Status201Created);
    }

    /// <summary>Where the callbacks lead, without what else a caller may have put into them.</summary>
    private static string Addresses(string[]? uris) => string.Join(' ', (uris ?? []).Take(6)
        .Select(uri => Uri.TryCreate(uri, UriKind.Absolute, out var parsed) ? $"{parsed.Scheme}://{parsed.Authority}{parsed.AbsolutePath}" : "(not an address)")
        .Select(address => address.Length > 200 ? address[..200] : address));

    // A client may supply the same resource from both discovery and explicit configuration.
    // This server issues single-audience grants. Reject distinct targets and all other duplicates.
    private static bool InvalidParameter(KeyValuePair<string, StringValues> parameter) =>
        parameter.Value.Count != 1 && (parameter.Key != "resource" || parameter.Value.Count == 0 ||
            parameter.Value.Any(value => value != parameter.Value[0]));

    private static async Task<IResult> AuthorizeAsync(HttpContext http, ConnectorRegistry registry,
        ConnectorService service, CancellationToken ct)
    {
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        var query = http.Request.Query;
        if (query.Any(InvalidParameter))
            return Error("invalid_request");
        var client = registry.ForRedirect(query["redirect_uri"].ToString());
        if (client == null || client.Id != query["client_id"].ToString())
            return Error("invalid_request");

        var state = query["state"].ToString();
        if (string.IsNullOrWhiteSpace(state) || state.Length > 2048 || state.Any(char.IsControl))
            return Error("invalid_request");
        IResult Reject(string code) => Results.Redirect($"{client.RedirectUri}?error={code}&state={Uri.EscapeDataString(state)}&iss={Uri.EscapeDataString(registry.Issuer)}");

        if (query["response_type"] != "code")
            return Reject("unsupported_response_type");
        var challenge = query["code_challenge"].ToString();
        if (query["code_challenge_method"] != "S256" || challenge.Length != 43 ||
            challenge.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
            (query.ContainsKey("response_mode") && query["response_mode"] != "query"))
            return Reject("invalid_request");
        var resource = query["resource"].FirstOrDefault() ?? registry.ResourceOf(client) ?? "";
        if (registry.Product(resource) is not { } product)
            return Reject("invalid_target");
        // Hosts may append offline_access even when it was already advertised by the resource.
        var scopes = query.ContainsKey("scope")
            ? query["scope"].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray()
            : [registry.ProductId(product) + ".read"];
        // Gemini may ask for everything that this server's metadata lists, which is every app's.
        if (client.Name == ConnectorRegistry.Gemini)
            scopes = [.. scopes.Where(scope => scope == ConnectorGrant.StayConnected ||
                ConnectorPermissions.Of(registry.ProductId(product)).Contains(scope))];
        if (!ConnectorPermissions.AreValid(registry.ProductId(product), scopes))
            return Reject("invalid_scope");
        return Results.Redirect(await service.RequestAsync(client, product, resource, scopes, challenge, state, ct));
    }

    private static async Task<IFormCollection?> FormAsync(HttpRequest request, CancellationToken ct, bool allowResource = false)
    {
        if (request.QueryString.HasValue || request.Headers.ContainsKey("Authorization") ||
            !string.Equals(request.ContentType?.Split(';')[0].Trim(), "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) ||
            !await BodyFitsAsync(request, ct))
            return null;
        try
        {
            var form = await request.ReadFormAsync(ct);
            return form.Any(p => allowResource ? InvalidParameter(p) : p.Value.Count != 1)
                || form.ContainsKey("client_secret") ? null : form;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static async Task<IResult> TokenAsync(HttpRequest request, ConnectorRegistry registry,
        ConnectorService service, CancellationToken ct)
    {
        if (await FormAsync(request, ct, allowResource: true) is not { } form)
            return Error("invalid_request");
        if (registry.Client(form["client_id"]) is not { } client)
            return Error("invalid_client");
        var resource = form["resource"].FirstOrDefault();
        if (resource != null && registry.Product(resource) == null)
            return Error("invalid_target");
        object? tokens;
        switch (form["grant_type"].ToString())
        {
            case "authorization_code":
                var verifier = form["code_verifier"].ToString();
                if (registry.ForRedirect(form["redirect_uri"].ToString()) is not { } callback || callback.Id != client.Id ||
                    form["code"].ToString().Length != 43 ||
                    verifier.Length is < 43 or > 128 || verifier.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.' or '_' or '~')))
                    return Error("invalid_grant");
                tokens = await service.ExchangeAsync(callback, resource, form["code"].ToString(), verifier, ct);
                break;
            case "refresh_token":
                var refresh = form["refresh_token"].ToString();
                if (refresh.Length != 49 || !refresh.StartsWith("jgmrt_", StringComparison.Ordinal))
                    return Error("invalid_grant");
                tokens = await service.RefreshAsync(client, resource, refresh, form["scope"], ct);
                break;
            default:
                return Error("unsupported_grant_type");
        }
        return tokens == null ? Error("invalid_grant") : Results.Ok(tokens);
    }

    private static async Task<IResult> RevokeAsync(HttpRequest request, ConnectorRegistry registry,
        ConnectorService service, CancellationToken ct)
    {
        if (await FormAsync(request, ct) is not { } form || string.IsNullOrEmpty(form["token"]))
            return Error("invalid_request");
        if (registry.Client(form["client_id"]) is not { } client)
            return Error("invalid_client");
        await service.RevokeAsync(client, form["token"].ToString(), ct);
        return Results.Ok();
    }
}
