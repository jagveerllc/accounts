using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Accounts.Application.Accounts;
using Accounts.Application.ClaimSync;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Keycloak;

/// <summary>The <c>Keycloak</c> configuration section: the admin client that writes claims, reads events and deletes users.</summary>
public sealed class KeycloakOptions
{
    public const string SectionName = "Keycloak";

    /// <summary>Keycloak's base URL as the API reaches it, for example <c>http://keycloak:8080</c>.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    public string Realm { get; set; } = "jagveer";

    /// <summary>Confidential client with a service account allowed to manage users. Default <c>accounts-admin</c>.</summary>
    public string ClientId { get; set; } = "accounts-admin";

    /// <summary>Secret.</summary>
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>
    /// Prefix of the per-product user attributes holding the claims: <c>{prefix}{product}</c>, e.g.
    /// <c>workspaces_chaox</c>. Default <c>workspaces_</c>.
    /// </summary>
    public string AttributePrefix { get; set; } = "workspaces_";

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);

    public Uri RealmUri(string path) =>
        new($"{BaseUrl.TrimEnd('/')}/realms/{Uri.EscapeDataString(Realm)}/{path.TrimStart('/')}");

    public Uri AdminUri(string path) =>
        new($"{BaseUrl.TrimEnd('/')}/admin/realms/{Uri.EscapeDataString(Realm)}/{path.TrimStart('/')}");
}

public sealed class KeycloakOptionsValidator : IValidateOptions<KeycloakOptions>
{
    public ValidateOptionsResult Validate(string? name, KeycloakOptions options)
    {
        var failures = new List<string>();
        if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out _))
            failures.Add("Keycloak:BaseUrl must be an absolute URL.");
        if (string.IsNullOrWhiteSpace(options.Realm))
            failures.Add("Keycloak:Realm is required.");
        if (string.IsNullOrWhiteSpace(options.ClientId) || string.IsNullOrWhiteSpace(options.ClientSecret))
            failures.Add("Keycloak:ClientId and Keycloak:ClientSecret are required.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>
/// Caches the admin client's access token (client credentials) until shortly before it expires. A failed
/// request is never cached; concurrent callers share one request.
/// </summary>
public sealed class KeycloakTokenCache
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expiresAt;

    public async Task<string> GetAsync(Func<CancellationToken, Task<(string Token, TimeSpan Lifetime)>> fetch,
        TimeProvider time, CancellationToken cancellationToken)
    {
        if (_token is { } cached && time.GetUtcNow() < _expiresAt)
            return cached;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_token is { } fresh && time.GetUtcNow() < _expiresAt)
                return fresh;
            var (token, lifetime) = await fetch(cancellationToken);
            _token = token;
            var margin = lifetime > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(30) : lifetime / 4;
            _expiresAt = time.GetUtcNow() + lifetime - margin;
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Invalidate() => _token = null;
}

/// <summary>
/// The Keycloak Admin REST API with the <c>accounts-admin</c> client's token (client credentials, cached until
/// shortly before it expires and fetched again once after a 401).
/// </summary>
public sealed class KeycloakAdminClient
{
    private readonly HttpClient _http;
    private readonly KeycloakOptions _options;
    private readonly KeycloakTokenCache _tokens;
    private readonly TimeProvider _time;
    private readonly ILogger<KeycloakAdminClient> _logger;

    public KeycloakAdminClient(
        HttpClient http, IOptions<KeycloakOptions> options, KeycloakTokenCache tokens, TimeProvider time,
        ILogger<KeycloakAdminClient> logger)
    {
        _http = http;
        _options = options.Value;
        _tokens = tokens;
        _time = time;
        _logger = logger;
    }

    public KeycloakOptions Options => _options;

    /// <summary>Sends a request to <c>{BaseUrl}/admin/realms/{Realm}/{path}</c>.</summary>
    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken cancellationToken)
    {
        var uri = _options.AdminUri(path);
        for (var attempt = 1; ; attempt++)
        {
            var token = await _tokens.GetAsync(FetchTokenAsync, _time, cancellationToken);
            var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (body is not null)
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

            var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 1)
            {
                // The cached token was revoked or the realm keys rotated: fetch a new one once.
                response.Dispose();
                _tokens.Invalidate();
                continue;
            }
            return response;
        }
    }

    public async Task EnsureSuccessAsync(HttpResponseMessage response, string action, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (body.Length > 500)
            body = body[..500];
        _logger.LogDebug("Keycloak could not {Action}: {Status} {Body}", action, (int)response.StatusCode, body);
        throw new HttpRequestException(
            $"Keycloak could not {action}: HTTP {(int)response.StatusCode} {body}".Trim(), null, response.StatusCode);
    }

    private async Task<(string Token, TimeSpan Lifetime)> FetchTokenAsync(CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsync(
            _options.RealmUri("protocol/openid-connect/token"),
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = _options.ClientId,
                ["client_secret"] = _options.ClientSecret
            }),
            cancellationToken);
        await EnsureSuccessAsync(response, "get an admin token", cancellationToken);

        var token = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken);
        var accessToken = token?["access_token"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Keycloak's token response has no access_token.");
        var expiresIn = token["expires_in"]?.GetValue<int>() ?? 60;
        return (accessToken, TimeSpan.FromSeconds(Math.Max(1, expiresIn)));
    }
}

/// <summary>
/// Writes the per-product claims to the Keycloak user attributes <c>workspaces_{product}</c> through the Admin
/// REST API. The user is read first: Keycloak's <c>PUT /users/{id}</c> replaces the whole attributes map, so the
/// other attributes are merged back in. The PUT carries only the user-profile fields Keycloak requires with an
/// attributes map (username, email, first and last name) and the attributes; everything else, such as
/// <c>emailVerified</c>, <c>enabled</c> or <c>requiredActions</c>, is left out, so a change made between the read
/// and the write isn't undone (checked on Keycloak 26.8.1). Unchanged values are skipped, so retries are harmless.
/// <para>
/// Race guard: just before the PUT the user is read again. If <c>email</c>, <c>emailVerified</c>, <c>firstName</c>,
/// <c>lastName</c> or <c>username</c> changed since the first read, nothing is written and the sync is tried again
/// in the next round (<see cref="ClaimWriteResult.Retry"/>); otherwise the PUT is built from the second read. Keycloak
/// has no <c>If-Match</c>, so a change between the second read and the PUT can still be overwritten (a window of
/// one request).
/// </para>
/// </summary>
public sealed class KeycloakClaimWriter : IClaimWriter
{
    /// <summary>User-profile fields Keycloak validates when a PUT includes attributes.</summary>
    private static readonly string[] ProfileFields = ["username", "email", "firstName", "lastName"];

    /// <summary>Fields that must not change between the first read and the write.</summary>
    private static readonly string[] GuardedFields = ["username", "email", "emailVerified", "firstName", "lastName"];

    private readonly KeycloakAdminClient _admin;

    public KeycloakClaimWriter(KeycloakAdminClient admin) => _admin = admin;

    public async Task<ClaimWriteResult> WriteAsync(
        string sub, IReadOnlyDictionary<string, string> claimsByProduct, CancellationToken cancellationToken)
    {
        var path = $"users/{Uri.EscapeDataString(sub)}";

        using var get = await _admin.SendAsync(HttpMethod.Get, path, null, cancellationToken);
        if (get.StatusCode == HttpStatusCode.NotFound)
            return ClaimWriteResult.UserNotFound;
        await _admin.EnsureSuccessAsync(get, "read the user", cancellationToken);

        var user = await ReadUserAsync(get, cancellationToken);
        if (!Merge(user, claimsByProduct))
            return ClaimWriteResult.Unchanged;

        // Read again just before writing: a profile change since the first read means retry, not overwrite.
        using var again = await _admin.SendAsync(HttpMethod.Get, path, null, cancellationToken);
        if (again.StatusCode == HttpStatusCode.NotFound)
            return ClaimWriteResult.UserNotFound;
        await _admin.EnsureSuccessAsync(again, "read the user", cancellationToken);
        var fresh = await ReadUserAsync(again, cancellationToken);
        if (GuardedFields.Any(field => !JsonNode.DeepEquals(user[field], fresh[field])))
            return ClaimWriteResult.Retry;
        Merge(fresh, claimsByProduct);

        var update = new JsonObject();
        foreach (var field in ProfileFields)
        {
            if (fresh[field] is { } value)
                update[field] = value.DeepClone();
        }
        update["attributes"] = (fresh["attributes"] as JsonObject ?? new JsonObject()).DeepClone();

        using var put = await _admin.SendAsync(HttpMethod.Put, path, update, cancellationToken);
        if (put.StatusCode == HttpStatusCode.NotFound)
            return ClaimWriteResult.UserNotFound;
        await _admin.EnsureSuccessAsync(put, "update the user", cancellationToken);
        return ClaimWriteResult.Written;
    }

    private static async Task<JsonObject> ReadUserAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) as JsonObject
        ?? throw new InvalidOperationException("Keycloak returned a user that isn't a JSON object.");

    /// <summary>Puts the claims into the user's attributes map. Returns true when any value changed.</summary>
    private bool Merge(JsonObject user, IReadOnlyDictionary<string, string> claimsByProduct)
    {
        if (user["attributes"] is not JsonObject attributes)
        {
            attributes = new JsonObject();
            user["attributes"] = attributes;
        }

        var changed = false;
        foreach (var (product, claimJson) in claimsByProduct.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            var name = _admin.Options.AttributePrefix + product;
            if (attributes[name] is JsonArray current &&
                current.Count == 1 && current[0]?.GetValueKind() == JsonValueKind.String &&
                current[0]!.GetValue<string>() == claimJson)
                continue;
            attributes[name] = new JsonArray(JsonValue.Create(claimJson));
            changed = true;
        }
        return changed;
    }
}

/// <summary>
/// Keycloak's stored user events (<c>GET /admin/realms/{realm}/events</c>, oldest first) and users. Needs the
/// realm to store REGISTER and LOGIN events and the admin client's service account to have
/// <c>realm-management</c> <c>view-events</c>.
/// </summary>
public sealed class KeycloakEventSource : IIdentityEventSource
{
    private readonly KeycloakAdminClient _admin;

    public KeycloakEventSource(KeycloakAdminClient admin) => _admin = admin;

    public async Task<IReadOnlyList<IdentityEvent>> GetEventsAsync(long fromTime, int first, int max, CancellationToken cancellationToken)
    {
        var path = $"events?type=REGISTER&type=LOGIN&dateFrom={fromTime}&direction=asc&first={first}&max={max}";
        using var response = await _admin.SendAsync(HttpMethod.Get, path, null, cancellationToken);
        await _admin.EnsureSuccessAsync(response, "read events", cancellationToken);

        var events = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) as JsonArray ?? [];
        return events.OfType<JsonObject>()
            .Select(e => new IdentityEvent(
                Text(e, "id"),
                e["time"]?.GetValueKind() == JsonValueKind.Number ? e["time"]!.GetValue<long>() : 0,
                Text(e, "type") ?? string.Empty,
                Text(e, "userId")))
            .OrderBy(e => e.Time)
            .ToList();
    }

    public async Task<IdentityUser?> GetUserAsync(string sub, CancellationToken cancellationToken)
    {
        using var response = await _admin.SendAsync(HttpMethod.Get, $"users/{Uri.EscapeDataString(sub)}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await _admin.EnsureSuccessAsync(response, "read the user", cancellationToken);

        if (JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) is not JsonObject user)
            return null;
        var name = string.Join(' ', new[] { Text(user, "firstName"), Text(user, "lastName") }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        return new IdentityUser(
            Text(user, "id") ?? sub,
            Text(user, "email"),
            user["emailVerified"]?.GetValueKind() == JsonValueKind.True,
            string.IsNullOrWhiteSpace(name) ? null : name,
            Text(user, "username"));
    }

    private static string? Text(JsonObject node, string property) =>
        node[property]?.GetValueKind() == JsonValueKind.String ? node[property]!.GetValue<string>() : null;
}

/// <summary>
/// Deletes a Keycloak user (<c>DELETE /admin/realms/{realm}/users/{id}</c>), which also ends its sessions. Needs the
/// admin client's <c>manage</c> permission on users (the realm's fine-grained permission, or <c>manage-users</c>).
/// </summary>
public sealed class KeycloakUserDeleter : IIdentityUserDeleter
{
    private readonly KeycloakAdminClient _admin;

    public KeycloakUserDeleter(KeycloakAdminClient admin) => _admin = admin;

    public async Task<IdentityDeleteResult> DeleteAsync(string sub, CancellationToken cancellationToken)
    {
        using var response = await _admin.SendAsync(HttpMethod.Delete, $"users/{Uri.EscapeDataString(sub)}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return IdentityDeleteResult.NotFound;
        await _admin.EnsureSuccessAsync(response, "delete the user", cancellationToken);
        return IdentityDeleteResult.Deleted;
    }
}
