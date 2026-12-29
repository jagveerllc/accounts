using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Accounts.Application.Common;
using Accounts.Application.Catalog;
using Accounts.Domain.Connectors;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Connectors;

public sealed class ConnectorOptions
{
    public bool Enabled { get; set; }
    public List<ConnectorRedirect> AdditionalRedirects { get; set; } = [];
    public List<ConnectorGeminiApp> GeminiApps { get; set; } = [];
}

public sealed class ConnectorRedirect
{
    public string ClientName { get; set; } = "";
    public string RedirectUri { get; set; } = "";
}

/// <summary>
/// An app of yours in Google's Connected Apps. The six callbacks that its console shows for the app all end with one name.
/// </summary>
public sealed class ConnectorGeminiApp
{
    public string Product { get; set; } = "";
    public string Callback { get; set; } = "";
}

/// <summary>
/// Refuses at startup what <see cref="ConnectorRegistry"/> would refuse (callbacks, origins), with its message.
/// </summary>
public sealed class ConnectorOptionsValidator(IOptions<AppOptions> app, ProductCatalog? catalog = null) : IValidateOptions<ConnectorOptions>
{
    public ValidateOptionsResult Validate(string? name, ConnectorOptions options)
    {
        try
        {
            _ = new ConnectorRegistry(Options.Create(options), app, catalog);
            return ValidateOptionsResult.Success;
        }
        catch (InvalidOperationException ex)
        {
            return ValidateOptionsResult.Fail(ex.Message);
        }
    }
}

public sealed record ConnectorClient(string Id, string Name, string RedirectUri, string? LoopbackHost = null,
    int? LoopbackPort = null)
{
    /// <summary>
    /// Gemini keeps the first refresh token that it gets, as Google's account linking does, so its token isn't replaced when
    /// it is used. Google's servers hold it, never a browser or a device.
    /// </summary>
    public bool KeepsRefreshToken => Name == ConnectorRegistry.Gemini;
}

/// <summary>
/// A closed registry of public PKCE clients and product resources. Registration can only discover an
/// existing client. Client-supplied names, web metadata and callback origins are never trusted.
/// </summary>
public sealed partial class ConnectorRegistry
{
    public const string Gemini = "Gemini";
    private const string ChatGpt = "ChatGPT";

    /// <summary>
    /// A service whose callbacks end with the name of one connection. The client ID ends with that name too, so nothing is
    /// stored for a registration, and a code or token of one connection is worth nothing to another.
    /// </summary>
    private sealed record ConnectionCallbacks(string Name, string IdPrefix, string UriPrefix, Regex Connection);

    private static readonly ConnectionCallbacks GeminiConnections =
        new(Gemini, "jg_gemini_", "https://oauth-redirect.googleusercontent.com/r/", GeminiConnection());

    private static readonly ConnectionCallbacks[] PerConnection =
    [
        GeminiConnections,
        new(ChatGpt, "jg_chatgpt_", "https://chatgpt.com/connector/oauth/", ChatGptConnection())
    ];

    private readonly Dictionary<string, ConnectorClient> _clients = [];
    private readonly Dictionary<string, string> _products = [];
    private readonly Dictionary<string, string> _geminiApps = [];
    private readonly Dictionary<string, string> _types = [];

    public ConnectorRegistry(IOptions<ConnectorOptions> options, IOptions<AppOptions> app, ProductCatalog? catalog = null)
    {
        Permissions = new ConnectorPermissions(catalog);
        Enabled = options.Value.Enabled;
        Issuer = app.Value.PublicUrl.TrimEnd('/');
        Add("Claude", "https://claude.ai/api/mcp/auth_callback");
        Add(ChatGpt, "https://chatgpt.com/connector_platform_oauth_redirect");
        foreach (var client in options.Value.AdditionalRedirects)
            Add(client.ClientName, client.RedirectUri);
        foreach (var listed in options.Value.GeminiApps)
            if (!app.Value.ProductLinks.ContainsKey(listed.Product) || !GeminiApp().IsMatch(listed.Callback)
                || !_geminiApps.TryAdd(GeminiConnections.IdPrefix + listed.Callback, listed.Product))
                throw new InvalidOperationException("Invalid Connectors:GeminiApps. Each needs a Product of App:ProductLinks and a Callback of " +
                    "its own, which is what follows /r/ in the addresses that Google's console shows.");
        // Native apps choose an ephemeral port when starting each authorization (RFC 8252).
        // A local process cannot prove its name. Use one unverified public client per literal host.
        foreach (var host in new[] { "127.0.0.1", "localhost" })
            Register("Desktop client", $"http://{host}/callback", host);

        // Existing connections remain revocable even when their resource is disabled.
        if (catalog != null)
            foreach (var instance in catalog.Products.Values)
                _types[instance.Key] = instance.ProductId;
        if (!Enabled)
            return;
        CheckOrigin(Issuer);
        foreach (var key in app.Value.ProductLinks.Keys)
        {
            var instance = catalog?.FindProduct(key);
            var canonical = instance?.ProductId ?? key;
            if (catalog != null && instance == null ||
                instance is { ConnectorsEnabled: false } or { Suspended: true } || !Permissions.Has(canonical))
                continue;
            if (AppOptions.Link(app.Value.ProductLinks.GetValueOrDefault(key)?.AppUrl) is not { } link)
                continue;
            var origin = link.TrimEnd('/');
            CheckOrigin(origin);
            if (!_products.TryAdd(origin + "/mcp", key))
                throw new InvalidOperationException("Connectors require distinct product origins.");
        }
        if (_products.Count == 0 && catalog?.HasInstanceBindings == true &&
            !catalog.Products.Values.Any(i => i.ConnectorsEnabled && !i.Suspended))
        {
            Enabled = false;
            return;
        }
        if (_products.Count == 0)
            throw new InvalidOperationException("Connectors require at least one supported App:ProductLinks AppUrl.");
    }

    public bool Enabled { get; }
    public ConnectorPermissions Permissions { get; }
    public string Issuer { get; }
    public string ProductId(string instance) => _types.GetValueOrDefault(instance) ?? instance;
    public IEnumerable<string> SupportedScopes => _products.Values.SelectMany(p => Permissions.Of(ProductId(p)))
        .Distinct(StringComparer.Ordinal).Append(ConnectorGrant.StayConnected);

    /// <summary>
    /// The client that registers with these callbacks. Gemini names the six relays of Google together, for one connection of
    /// one person or for one listed app, and uses the first of them. Every other client has one callback.
    /// </summary>
    public ConnectorClient? ForRegistration(string[]? uris) => uris switch
    {
        [{ } uri] => ForRedirect(uri),
        { Length: > 1 and <= 6 } when uris.Select(uri => GeminiRelay().Match(uri ?? "").Groups[1].Value).Distinct().ToArray() is [{ Length: > 0 } connection]
            => Client(GeminiConnections.IdPrefix + connection),
        _ => null
    };

    public ConnectorClient? ForRedirect(string uri)
    {
        if (PerConnection.FirstOrDefault(c => uri.StartsWith(c.UriPrefix, StringComparison.Ordinal)) is { } service)
            return Client(service.IdPrefix + uri[service.UriPrefix.Length..]);
        if (_clients.Values.SingleOrDefault(c => c.LoopbackHost == null && c.RedirectUri == uri) is { } hosted)
            return hosted;
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed))
            return null;
        var native = _clients.Values.SingleOrDefault(c => c.LoopbackHost == parsed.Host);
        // Compare the raw callback, excluding aliases, userinfo, query strings and normalized paths.
        return native != null && Callback(native.Id, parsed.Port) is { } callback && callback.RedirectUri == uri
            ? callback : null;
    }

    public ConnectorClient? Callback(string id, int? port)
    {
        if (Client(id) is not { } client)
            return null;
        if (client.LoopbackHost == null)
            return port == null ? client : null;
        return port is > 0 and <= 65535
            ? client with { RedirectUri = $"http://{client.LoopbackHost}:{port}/callback", LoopbackPort = port }
            : null;
    }

    public ConnectorClient? Client(string? id)
    {
        if (id == null)
            return null;
        if (PerConnection.FirstOrDefault(c => id.StartsWith(c.IdPrefix, StringComparison.Ordinal)) is not { } service)
            return _clients.GetValueOrDefault(id);
        var connection = id[service.IdPrefix.Length..];
        return service.Connection.IsMatch(connection) || _geminiApps.ContainsKey(id) ? new(id, service.Name, service.UriPrefix + connection) : null;
    }

    public string? Product(string? resource) => resource == null ? null : _products.GetValueOrDefault(resource);

    /// <summary>
    /// The resource of a Gemini connection that didn't name one. A listed app has its own. The callback of a person's connection
    /// ends with the host of the MCP address, with underscores for the dots.
    /// </summary>
    public string? ResourceOf(ConnectorClient client)
    {
        if (client.Name != Gemini) return null;
        if (_geminiApps.TryGetValue(client.Id, out var product))
            return _products.FirstOrDefault(p => p.Value == product).Key;
        var id = client.Id.Replace('.', '_');
        var matches = _products.Keys.Where(resource =>
            id.EndsWith("-" + new Uri(resource).Host.Replace('.', '_'), StringComparison.Ordinal)).Take(2).ToArray();
        return matches is [var resource] ? resource : null;
    }

    // Google binds these relays to the person who added the server (user_bound). Its others belong to any Cloud project, so
    // only those of GeminiApps are known.
    [GeneratedRegex(@"\Auser_bound_custom-mcp-[A-Za-z0-9._-]{1,200}\z", RegexOptions.CultureInvariant)]
    private static partial Regex GeminiConnection();

    [GeneratedRegex(@"\A(?!user_bound_)[A-Za-z0-9_-][A-Za-z0-9._-]{0,199}\z", RegexOptions.CultureInvariant)]
    private static partial Regex GeminiApp();

    [GeneratedRegex(@"\Ahttps://oauth-redirect(?:-sandbox|-test)?\.googleusercontent\.com/[ra]/([A-Za-z0-9._-]+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex GeminiRelay();

    // OpenAI calls it a callback ID and promises nothing about its form.
    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,200}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChatGptConnection();

    private void Add(string name, string uri)
    {
        if (name is not (ChatGpt or "Claude") || !Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
            || parsed.Scheme != "https" || parsed.UserInfo != "" || parsed.Query != "" || parsed.Fragment != ""
            || parsed.AbsoluteUri != uri || uri.Contains('*') || ForRedirect(uri) != null)
            throw new InvalidOperationException("Invalid Connectors callback. Use a unique, exact HTTPS ChatGPT or Claude redirect URI.");
        Register(name, uri);
    }

    private void Register(string name, string uri, string? loopbackHost = null)
    {
        // A public identifier, stable across replicas. A change of issuer, callback or client invalidates old grants.
        var id = "jg_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{Issuer}|{name}|{uri}")));
        _clients.Add(id, new ConnectorClient(id, name, uri, loopbackHost));
    }

    private static void CheckOrigin(string origin)
    {
        if (!AppOptions.IsValidPublicUrl(origin) || new Uri(origin).GetLeftPart(UriPartial.Authority) != origin ||
            new Uri(origin).UserInfo != "" || (!origin.StartsWith("https://", StringComparison.Ordinal) && !AppOptions.IsLocalUrl(origin)))
            throw new InvalidOperationException("Connectors require canonical HTTPS origins for Accounts and product apps (HTTP on localhost only).");
    }
}
