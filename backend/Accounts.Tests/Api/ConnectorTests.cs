using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Accounts.Application.Connectors;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Accounts.Tests.Api;

public sealed class ConnectorTests
{
    private const string Metadata = "/.well-known/oauth-authorization-server";
    private const string Api = "/api/oauth";
    private const string Inspect = "/v1/oauth/introspect";
    private const string Claude = "https://claude.ai/api/mcp/auth_callback";
    private const string Chat = "https://chatgpt.com/connector_platform_oauth_redirect";
    private const string ChatConnection = "https://chatgpt.com/connector/oauth/";
    private const string Chaox = "https://app.chaox.test/mcp";
    private const string Caxadia = "https://app.caxadia.test/mcp";
    private const string Arxtic = "https://app.arxtic.test/mcp";
    private const string Biostox = "https://app.biostox.test/mcp";
    private const string Ayrport = "https://app.ayrport.test/mcp";
    private const string Xygnal = "https://app.xygnal.test/mcp";
    private const string Verifier = "abcdefghijklmnopqrstuvwxyz0123456789ABCDEFGHIJK";
    private const string State = "abc+def!&iss=oops";
    private static readonly string ExampleToken = "jgmcp_" + new string('A', 43);
    private const string Offline = "chaox.read chaox.write offline_access";

    private static Dictionary<string, string?> Settings() => new()
    {
        ["Connectors:Enabled"] = "true",
        ["App:ProductLinks:chaox:AppUrl"] = "https://app.chaox.test/",
        ["App:ProductLinks:caxadia:AppUrl"] = "https://app.caxadia.test",
        ["App:ProductLinks:arxtic:AppUrl"] = "https://app.arxtic.test",
        ["App:ProductLinks:biostox:AppUrl"] = "https://app.biostox.test",
        ["App:ProductLinks:ayrport:AppUrl"] = "https://app.ayrport.test",
        ["App:ProductLinks:xygnal:AppUrl"] = "https://app.xygnal.test"
    };

    private static AccountsApiFactory Enabled(string? postgres = null, Action<IServiceCollection>? services = null) =>
        new(Settings(), services, postgres);

    private static HttpClient Browser(AccountsApiFactory app) =>
        app.CreateClient(new() { AllowAutoRedirect = false });

    private static HttpClient Service(AccountsApiFactory app, string product = "chaox") =>
        app.ClientFor(TestTokens.Service(product + "-service"));

    private static async Task<string> Register(HttpClient browser, string redirect = Claude)
    {
        var registration = await browser.PostJsonAsync(Api + "/register", new
        {
            redirect_uris = new[] { redirect }, token_endpoint_auth_method = "none",
            client_name = "untrusted", logo_uri = "https://untrusted.test/"
        }, HttpStatusCode.Created);
        registration.Str("client_name").Should().Be(redirect switch
        {
            Claude => "Claude",
            Chat => "ChatGPT",
            _ => redirect.StartsWith(ChatConnection, StringComparison.Ordinal) ? "ChatGPT" : "Desktop client"
        });
        registration.GetProperty("redirect_uris")[0].GetString().Should().Be(redirect);
        registration.GetRawText().Should().NotContain("untrusted").And.NotContain("client_secret");
        return registration.Str("client_id");
    }

    private static string Authorize(string client, string scope = Offline, string resource = Chaox, string redirect = Claude) =>
        QueryHelpers.AddQueryString(Api + "/authorize", new Dictionary<string, string?>
        {
            ["client_id"] = client, ["response_type"] = "code", ["state"] = State, ["resource"] = resource,
            ["scope"] = scope, ["redirect_uri"] = redirect, ["code_challenge_method"] = "S256",
            ["code_challenge"] = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)))
        });

    private static async Task<string> Ticket(HttpClient browser, string client, string scope = Offline,
        string resource = Chaox, string redirect = Claude, string extraQuery = "")
    {
        var response = await browser.GetAsync(Authorize(client, scope, resource, redirect) + extraQuery);
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var url = response.Headers.Location!;
        url.GetLeftPart(UriPartial.Path).Should().Be(AccountsApiFactory.PublicUrl + "/connect/consent");
        return Request(url);
    }

    /// <summary>The request's secret, which is in the fragment: a browser sends that to no server.</summary>
    private static string Request(Uri consent)
    {
        consent.Query.Should().BeEmpty();
        var ticket = QueryHelpers.ParseQuery(consent.Fragment[1..])["request"].ToString();
        ticket.Should().HaveLength(43);
        return ticket;
    }

    private static Task<JsonElement> Open(TestUser user, string? request, HttpStatusCode expected = HttpStatusCode.OK) =>
        user.Client.PostJsonAsync(Api + "/requests/open", new { request }, expected);

    private static Task<JsonElement> Approve(TestUser user, string request, string? workspaceId, string[] scopes, HttpStatusCode expected) =>
        user.Client.PostJsonAsync(Api + "/requests/decide", new { request, approve = true, workspaceId, scopes }, expected);

    private static Task<JsonElement> Deny(TestUser user, string? request, HttpStatusCode expected) =>
        user.Client.PostJsonAsync(Api + "/requests/decide", new { request, approve = false }, expected);

    private static async Task<string> Decide(TestUser user, string ticket, string workspaceId, string scope,
        string redirect = Claude)
    {
        var result = await Approve(user, ticket, workspaceId, scope.Split(' '), HttpStatusCode.OK);
        var url = new Uri(result.Str("redirectUrl"));
        url.GetLeftPart(UriPartial.Path).Should().Be(redirect);
        var parameters = QueryHelpers.ParseQuery(url.Query);
        parameters["state"].ToString().Should().Be(State);
        parameters["iss"].ToString().Should().Be(AccountsApiFactory.PublicUrl);
        return parameters["code"].ToString();
    }

    private static async Task<string> Code(TestUser user, HttpClient browser, string client,
        string scope = Offline, string? workspace = null)
    {
        var path = await Ticket(browser, client, scope);
        var preview = await Open(user, path);
        return await Decide(user, path, workspace ?? preview.GetProperty("workspaces")[0].Str("id"), scope);
    }

    private static async Task<JsonElement> Form(HttpClient browser, Dictionary<string, string> fields,
        HttpStatusCode expected = HttpStatusCode.OK, string path = "/token")
    {
        var response = await browser.PostAsync(Api + path, new FormUrlEncodedContent(fields));
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return await ApiExtensions.ReadAsync(response, expected);
    }

    private static Task<JsonElement> Exchange(HttpClient browser, string client, string code, HttpStatusCode expected = HttpStatusCode.OK,
        string verifier = Verifier, string resource = Chaox, string redirect = Claude) =>
        Form(browser, new()
        {
            ["client_id"] = client, ["grant_type"] = "authorization_code", ["code"] = code,
            ["code_verifier"] = verifier, ["redirect_uri"] = redirect, ["resource"] = resource
        }, expected);

    private static Task<JsonElement> Refresh(HttpClient browser, string client, string refresh, HttpStatusCode expected = HttpStatusCode.OK) =>
        Form(browser, new() { ["client_id"] = client, ["grant_type"] = "refresh_token", ["refresh_token"] = refresh }, expected);

    private static async Task<bool> Active(HttpClient service, string token) =>
        (await service.PostJsonAsync(Inspect, new { product = "chaox", resource = Chaox, token }, HttpStatusCode.OK))
        .GetProperty("active").GetBoolean();

    [Fact]
    public void Gemini_must_specify_the_resource_when_two_apps_share_a_host()
    {
        var app = new Accounts.Application.Common.AppOptions { PublicUrl = "https://account.example.com" };
        app.ProductLinks["chaox"] = new() { AppUrl = "http://localhost:4100" };
        app.ProductLinks["ayrport"] = new() { AppUrl = "http://localhost:4200" };
        var registry = new ConnectorRegistry(Options.Create(new ConnectorOptions { Enabled = true }), Options.Create(app));
        registry.ResourceOf(new ConnectorClient("jg_gemini_user_bound_custom-mcp-xyz-localhost", "Gemini", Relay)).Should().BeNull();
    }

    [Fact]
    public async Task A_disabled_marketplace_still_answers_its_own_apps_with_no_offers()
    {
        await using var app = Enabled();
        var service = Service(app);
        (await service.GetJsonAsync("/v1/commerce/offers?product=chaox")).GetProperty("offers").GetArrayLength().Should().Be(0);
        await service.GetJsonAsync("/v1/commerce/offers?product=ayrport", HttpStatusCode.Forbidden);
    }

    [Fact]
    public void Invalid_settings_are_refused_at_startup_by_name()
    {
        var app = Options.Create(new Accounts.Application.Common.AppOptions { PublicUrl = "https://account.example.com" });
        var validator = new ConnectorOptionsValidator(app);
        validator.Validate(null, new ConnectorOptions()).Succeeded.Should().BeTrue("off, with nothing else set");
        var noProducts = validator.Validate(null, new ConnectorOptions { Enabled = true });
        noProducts.Failed.Should().BeTrue();
        noProducts.FailureMessage.Should().Contain("App:ProductLinks");
        validator.Validate(null, new ConnectorOptions
        {
            AdditionalRedirects = [new ConnectorRedirect { ClientName = "Other", RedirectUri = "https://example.com/cb" }]
        }).FailureMessage.Should().Contain("Connectors callback");

        app.Value.ProductLinks["chaox"] = new() { AppUrl = "https://app.chaox.test" };
        ValidateOptionsResult Listed(params (string Product, string Callback)[] apps) => validator.Validate(null, new ConnectorOptions
        {
            Enabled = true, GeminiApps = [.. apps.Select(a => new ConnectorGeminiApp { Product = a.Product, Callback = a.Callback })]
        });
        Listed(("chaox", "id-app_chaox_test")).Succeeded.Should().BeTrue();
        foreach (var apps in new (string, string)[][]
                 {
                     [("arxtic", "id-app_arxtic_test")], [("chaox", "")], [("chaox", "id/../other")], [("chaox", "https://oauth-redirect.googleusercontent.com/r/id")],
                     [("chaox", Connection)], [("chaox", "id"), ("chaox", "id")]
                 })
            Listed(apps).FailureMessage.Should().Contain("Connectors:GeminiApps");
    }

    [Fact]
    public async Task Disabled_by_default_no_issuer_or_token_surface()
    {
        await using var app = new AccountsApiFactory();
        var browser = Browser(app);
        (await browser.GetJsonAsync("/api/config")).GetProperty("settings").GetProperty("connectors").GetBoolean().Should().BeFalse();
        (await browser.GetAsync(Metadata)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await browser.PostAsync(Api + "/token", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Service(app).PostAsync(Inspect, null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var connections = await new TestUser(app, "Alice").Client.GetJsonAsync(Api + "/connections");
        connections.GetProperty("enabled").GetBoolean().Should().BeFalse();
    }

    // Leave Content-Length unset and split the payload across writes, including the last byte.
    [Theory]
    [InlineData("/register", false)]
    [InlineData("/register", true)]
    [InlineData("/token", false)]
    [InlineData("/token", true)]
    [InlineData("/revoke", false)]
    [InlineData("/revoke", true)]
    public async Task OAuth_limits_declared_and_streamed_bodies_before_parsing(string path, bool streamed)
    {
        await using var app = Enabled();
        using var browser = Browser(app);
        var registration = path == "/register";
        var payload = registration
            ? JsonSerializer.Serialize(new { redirect_uris = new[] { Claude } })
            : $"client_id={Uri.EscapeDataString(await Register(browser))}&token=unknown&grant_type=other&padding=";
        foreach (var size in new[] { 16384, 16385 })
        {
            var bytes = Encoding.UTF8.GetBytes(payload.PadRight(size, registration ? ' ' : 'x'));
            using HttpContent body = streamed ? new StreamingContent(bytes) : new ByteArrayContent(bytes);
            body.Headers.ContentType = new(registration ? "application/json" : "application/x-www-form-urlencoded");
            using var request = new HttpRequestMessage(HttpMethod.Post, Api + path) { Content = body };
            if (streamed)
                request.Headers.TransferEncodingChunked = true;
            using var response = await browser.SendAsync(request);
            if (size > 16384)
            {
                var error = await ApiExtensions.ReadAsync(response, HttpStatusCode.BadRequest);
                error.Str("error").Should().Be(registration ? "invalid_client_metadata" : "invalid_request");
            }
            else if (path == "/token")
            {
                // A valid form reached grant validation.
                var error = await ApiExtensions.ReadAsync(response, HttpStatusCode.BadRequest);
                error.Str("error").Should().Be("unsupported_grant_type");
            }
            else
                response.StatusCode.Should().Be(registration ? HttpStatusCode.Created : HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task Registration_and_authorization_are_closed_to_untrusted_redirects_and_wrong_scopes()
    {
        await using var app = Enabled();
        var browser = Browser(app);
        (await browser.GetJsonAsync("/api/config")).GetProperty("settings").GetProperty("connectors").GetBoolean().Should().BeTrue();
        using var discovery = await browser.GetAsync(Metadata);
        (discovery.Headers.CacheControl?.Public).Should().BeTrue();
        (discovery.Headers.CacheControl?.MaxAge).Should().Be(TimeSpan.FromMinutes(5));
        var metadata = await browser.GetJsonAsync(Metadata);
        metadata.Str("issuer").Should().Be(AccountsApiFactory.PublicUrl);
        metadata.GetProperty("authorization_response_iss_parameter_supported").GetBoolean().Should().BeTrue();
        metadata.GetProperty("code_challenge_methods_supported")[0].GetString().Should().Be("S256");
        metadata.GetProperty("scopes_supported").EnumerateArray().Select(s => s.GetString()).Should().Contain(
            ["arxtic.read", "arxtic.comment", "arxtic.suggest", "arxtic.apply", "arxtic.manage",
                "biostox.read", "biostox.follow", "biostox.views", "ayrport.read", "ayrport.write", "ayrport.project", "ayrport.publish"]);
        foreach (var redirect in new[] { Claude + "/", Chat + "?next=https://untrusted.test", "https://claude.ai.evil.test/api/mcp/auth_callback" })
            (await browser.PostJsonAsync(Api + "/register", new { redirect_uris = new[] { redirect } },
                HttpStatusCode.BadRequest)).Str("error").Should().Be("invalid_redirect_uri");
        await browser.PostJsonAsync(Api + "/register", new { redirect_uris = new[] { Chat, Claude } }, HttpStatusCode.BadRequest);
        await browser.PostJsonAsync(Api + "/register", new { redirect_uris = new[] { Chat }, token_endpoint_auth_method = "client_secret_basic" },
            HttpStatusCode.BadRequest);

        var client = await Register(browser);
        (await Register(browser, Chat)).Should().NotBe(client);
        (await browser.GetAsync(Authorize(client, redirect: Chat))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await browser.GetAsync(Authorize(client) + "&resource=other")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        foreach (var url in new[] { Authorize(client, "chaox.read caxadia.post"), Authorize(client, "chaox.write"),
                     Authorize(client, resource: Chaox + "/"), Authorize(client).Replace("S256", "plain") })
        {
            var rejected = (await browser.GetAsync(url)).Headers.Location!;
            rejected.GetLeftPart(UriPartial.Path).Should().Be(Claude);
            var parameters = QueryHelpers.ParseQuery(rejected.Query);
            parameters.ContainsKey("error").Should().BeTrue();
            parameters["iss"].ToString().Should().Be(AccountsApiFactory.PublicUrl);
            parameters["state"].ToString().Should().Be(State);
        }
    }

    [Fact]
    public async Task Desktop_registration_and_authorization_require_exact_loopback_host_port_and_callback()
    {
        await using var app = Enabled();
        var browser = Browser(app);
        var client = await Register(browser, "http://127.0.0.1:5001/callback");
        foreach (var uri in new[]
                 {
                     "http://127.0.0.1/callback", "http://127.0.0.1:0/callback", "http://localhost:65536/callback",
                     "http://localhost.invalid:5555/callback", "http://127.1:5555/callback", "http://0.0.0.0:5555/callback",
                     "https://127.0.0.1:5555/callback", "http://x@localhost:5555/callback", "http://localhost:5555/callback/",
                     "http://localhost:5555/a/../callback", "http://localhost:5555/callback?x", "http://localhost:5555/callback#"
                 })
        {
            await browser.PostJsonAsync(Api + "/register", new { redirect_uris = new[] { uri } }, HttpStatusCode.BadRequest);
            (await browser.GetAsync(Authorize(client, redirect: uri))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        foreach (var uri in new[] { "http://localhost:5001/callback", Claude })
            (await browser.GetAsync(Authorize(client, redirect: uri))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    public async Task Desktop_port_can_vary_per_request_and_is_bound_at_consent_and_exchange(string host)
    {
        await using var app = Enabled();
        var browser = Browser(app);
        var user = new TestUser(app, "Alice");
        var registered = $"http://{host}:49152/callback";
        var redirect = $"http://{host}:53266/callback";
        var client = await Register(browser, registered);
        (await Register(browser, redirect)).Should().Be(client);
        const string scope = "arxtic.read arxtic.apply offline_access";
        var authorize = Authorize(client, scope, Arxtic, redirect);
        foreach (var extra in new[] { "&resource=" + Biostox, "&redirect_uri=" + redirect, "&state=again" })
            (await browser.GetAsync(authorize + extra)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var ticket = await Ticket(browser, client, scope, Arxtic, redirect, "&resource=" + Arxtic);
        var preview = await Open(user, ticket);
        preview.Str("clientName").Should().Be("Desktop client");
        preview.Str("redirectUri").Should().Be(redirect);
        preview.Str("redirectHost").Should().Be(host);
        var code = await Decide(user, ticket, preview.GetProperty("workspaces")[0].Str("id"), scope, redirect);
        await Exchange(browser, client, code, HttpStatusCode.BadRequest, resource: Arxtic, redirect: registered);
        await Exchange(browser, client, code, HttpStatusCode.BadRequest, resource: Biostox, redirect: redirect);
        var fields = new Dictionary<string, string>
        {
            ["client_id"] = client, ["grant_type"] = "authorization_code", ["code"] = code,
            ["code_verifier"] = Verifier, ["redirect_uri"] = redirect, ["resource"] = Arxtic
        };
        Task<HttpResponseMessage> Repeated(string key, string value) =>
            browser.PostAsync(Api + "/token", new FormUrlEncodedContent(fields.Append(new(key, value))));
        (await Repeated("resource", Biostox)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Repeated("code", code)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var tokens = await ApiExtensions.ReadAsync(await Repeated("resource", Arxtic), HttpStatusCode.OK);
        var renewed = await Refresh(browser, client, tokens.Str("refresh_token"));
        renewed.Str("scope").Should().Be(scope);
        var req = new { product = "arxtic", resource = Arxtic, token = renewed.Str("access_token") };
        (await Service(app, "arxtic").PostJsonAsync(Inspect, req, HttpStatusCode.OK)).Str("client_name").Should().Be("Desktop client");
        await Form(browser, new() { ["client_id"] = client, ["token"] = req.token }, path: "/revoke");
        (await Service(app, "arxtic").PostJsonAsync(Inspect, req, HttpStatusCode.OK)).GetProperty("active").GetBoolean().Should().BeFalse();
    }

    /// <summary>What OpenAI's plugin page registers: a callback with an ID of its own for every connection.</summary>
    [Theory]
    [InlineData("arxtic", Arxtic, "arxtic.read arxtic.comment arxtic.suggest arxtic.apply arxtic.manage offline_access")]
    [InlineData("ayrport", Ayrport, "ayrport.read ayrport.write ayrport.project ayrport.publish offline_access")]
    [InlineData("biostox", Biostox, "biostox.read biostox.follow biostox.views offline_access")]
    [InlineData("caxadia", Caxadia, "caxadia.read caxadia.drafts caxadia.post offline_access")]
    [InlineData("chaox", Chaox, "chaox.read chaox.source chaox.write chaox.run offline_access")]
    [InlineData("xygnal", Xygnal, "xygnal.read xygnal.triage xygnal.drafts xygnal.outcomes offline_access")]
    public async Task ChatGPT_connects_every_app_with_a_callback_of_its_own(string product, string resource, string scope)
    {
        await using var app = Enabled();
        var browser = Browser(app);
        var user = new TestUser(app, "Alice");
        const string redirect = ChatConnection + "CvGqWES8-s_v";
        var registered = await browser.PostJsonAsync(Api + "/register", new
        {
            client_name = "ChatGPT", redirect_uris = new[] { redirect }, grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" }, token_endpoint_auth_method = "none"
        }, HttpStatusCode.Created);
        registered.GetProperty("redirect_uris").EnumerateArray().Select(uri => uri.GetString()).Should().Equal(redirect);
        registered.Str("token_endpoint_auth_method").Should().Be("none");
        var client = registered.Str("client_id");

        var ticket = await Ticket(browser, client, scope, resource, redirect);
        var preview = await Open(user, ticket);
        preview.Str("clientName").Should().Be("ChatGPT");
        preview.Str("redirectHost").Should().Be("chatgpt.com");
        preview.Str("redirectUri").Should().Be(redirect);
        var granted = product + ".read offline_access";
        var code = await Decide(user, ticket, preview.GetProperty("workspaces")[0].Str("id"), granted, redirect);

        // The code belongs to this connection: not to another one, and not to the callback that all of ChatGPT shares.
        foreach (var other in new[] { ChatConnection + "another", Chat })
        {
            await Exchange(browser, client, code, HttpStatusCode.BadRequest, resource: resource, redirect: other);
            await Exchange(browser, await Register(browser, other), code, HttpStatusCode.BadRequest, resource: resource, redirect: other);
        }
        var issued = await Exchange(browser, client, code, resource: resource, redirect: redirect);
        var renewed = await Refresh(browser, client, issued.Str("refresh_token"));
        renewed.Str("refresh_token").Should().NotBe(issued.Str("refresh_token"));
        var inspected = await Service(app, product).PostJsonAsync(Inspect,
            new { product, resource, token = renewed.Str("access_token") }, HttpStatusCode.OK);
        inspected.Str("client_name").Should().Be("ChatGPT");
        inspected.Str("scope").Should().Be(granted);
    }

    private sealed class LogLines : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _lines = [];

        public string[] Lines => [.. _lines];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => _lines.Enqueue(formatter(state, exception));
    }

    [Fact]
    public async Task A_callback_that_only_looks_like_ChatGPTs_is_refused_and_named_in_the_log()
    {
        var log = new LogLines();
        await using var app = Enabled(services: services => services.AddSingleton<ILoggerProvider>(log));
        var browser = Browser(app);
        var client = await Register(browser, ChatConnection + "one");
        foreach (var uri in new[]
                 {
                     ChatConnection, ChatConnection + "one/", ChatConnection + "one/two", ChatConnection + "../one", ChatConnection + "one?x=1",
                     ChatConnection + "one#", ChatConnection + "%2e%2e", ChatConnection + new string('a', 201), ChatConnection + "one\n",
                     "http://chatgpt.com/connector/oauth/one", "https://chatgpt.com.evil.test/connector/oauth/one",
                     "https://x@chatgpt.com/connector/oauth/one", "https://chatgpt.com:444/connector/oauth/one"
                 })
        {
            (await browser.PostJsonAsync(Api + "/register", new { redirect_uris = new[] { uri } }, HttpStatusCode.BadRequest))
                .Str("error").Should().Be("invalid_redirect_uri");
            (await browser.GetAsync(Authorize(client, redirect: uri))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        (await browser.GetAsync(Authorize(client, redirect: ChatConnection + "two"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        await browser.PostJsonAsync(Api + "/register", new { redirect_uris = new[] { "https://me:secret@new.example.com/cb?code=secret", "nothing" } },
            HttpStatusCode.BadRequest);
        log.Lines.Should().ContainSingle(line => line.EndsWith("known: https://new.example.com/cb (not an address)", StringComparison.Ordinal));
        log.Lines.Should().NotContain(line => line.Contains("secret", StringComparison.Ordinal));
    }

    private const string Relay = "https://oauth-redirect.googleusercontent.com/r/";
    private const string Connection = "user_bound_custom-mcp-1a2b3c-app_ayrport_test";

    /// <summary>What Gemini registers: the six relays of Google, for one connection of one person.</summary>
    private static string[] Relays(string connection) =>
        [.. from path in new[] { "r", "a" }
            from host in new[] { "", "-sandbox", "-test" }
            select $"https://oauth-redirect{host}.googleusercontent.com/{path}/{connection}"];

    [Fact]
    public async Task Gemini_registers_all_its_relays_and_gets_a_public_client_for_one_connection()
    {
        await using var app = Enabled();
        var browser = Browser(app);
        Task<JsonElement> Registration(string[] uris, HttpStatusCode expected) => browser.PostJsonAsync(Api + "/register",
            new { redirect_uris = uris, token_endpoint_auth_method = "client_secret_basic", client_name = "untrusted" }, expected);

        var registered = await Registration(Relays(Connection), HttpStatusCode.Created);
        registered.Str("client_name").Should().Be("Gemini");
        registered.Str("token_endpoint_auth_method").Should().Be("none");
        registered.GetProperty("redirect_uris").EnumerateArray().Select(uri => uri.GetString()).Should().Equal(Relay + Connection);
        registered.GetRawText().Should().NotContain("client_secret").And.NotContain("untrusted");
        var client = registered.Str("client_id");
        (await Registration([Relay + Connection], HttpStatusCode.Created)).Str("client_id").Should().Be(client);

        // Google's other relays send the code to whoever made the Cloud project in the address.
        foreach (var uris in new string[][]
                 {
                     Relays("my-project"), [Relay + "my-project"], [.. Relays(Connection), Claude], [.. Relays(Connection)[..5], Relay + Connection + "x"],
                     [Relay + Connection + "?x=1"], [Relay + Connection + "/../my-project"], [Relay + "user_bound_custom-mcp-"],
                     ["https://oauth-redirect.googleusercontent.com.evil.test/r/" + Connection], ["http://oauth-redirect.googleusercontent.com/r/" + Connection], []
                 })
            (await Registration(uris, HttpStatusCode.BadRequest)).Str("error").Should().Be("invalid_redirect_uri");
        foreach (var other in new[] { Relay + Connection + "x", Relay + "my-project", Relays(Connection)[1], Claude })
            (await browser.GetAsync(Authorize(client, "ayrport.read", Ayrport, other))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await browser.GetAsync(Authorize("jg_gemini_my-project", "ayrport.read", Ayrport, Relay + "my-project")))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_app_listed_with_Google_connects_everyone_through_the_callbacks_of_that_app_alone()
    {
        const string listed = "example-app-id-app_chaox_test";
        var settings = Settings();
        settings["Connectors:GeminiApps:0:Product"] = "chaox";
        settings["Connectors:GeminiApps:0:Callback"] = listed;
        await using var app = new AccountsApiFactory(settings);
        var browser = Browser(app);
        Task<JsonElement> Registration(string[] uris, HttpStatusCode expected) =>
            browser.PostJsonAsync(Api + "/register", new { redirect_uris = uris }, expected);

        var registered = await Registration(Relays(listed), HttpStatusCode.Created);
        registered.Str("client_name").Should().Be("Gemini");
        registered.GetProperty("redirect_uris").EnumerateArray().Select(uri => uri.GetString()).Should().Equal(Relay + listed);
        var client = registered.Str("client_id");
        foreach (var uris in new string[][]
                 { Relays("other-app-id-app_chaox_test"), Relays(listed + "x"), Relays(listed.ToUpperInvariant()), [.. Relays(listed)[..5], Relay + Connection] })
            (await Registration(uris, HttpStatusCode.BadRequest)).Str("error").Should().Be("invalid_redirect_uri");
        (await Registration(Relays(Connection), HttpStatusCode.Created)).Str("client_id").Should().NotBe(client, "people still add servers of their own");

        foreach (var name in new[] { "Alice", "Bob" })
        {
            var user = new TestUser(app, name);
            var sent = await browser.GetAsync(Authorize(client, "chaox.read offline_access", redirect: Relay + listed)
                .Replace("&resource=" + Uri.EscapeDataString(Chaox), "", StringComparison.Ordinal));
            var ticket = Request(sent.Headers.Location!);
            var preview = await Open(user, ticket);
            preview.Str("resource").Should().Be(Chaox);
            var code = await Decide(user, ticket, preview.GetProperty("workspaces")[0].Str("id"), "chaox.read offline_access", Relay + listed);
            var issued = await Exchange(browser, client, code, redirect: Relay + listed);
            (await Refresh(browser, client, issued.Str("refresh_token"))).Str("refresh_token").Should().Be(issued.Str("refresh_token"));
            (await user.Client.GetJsonAsync(Api + "/connections")).GetProperty("connections").GetArrayLength().Should().Be(1);
        }
    }

    [Fact]
    public async Task Gemini_connects_without_naming_the_app_and_keeps_its_refresh_token()
    {
        await using var app = Enabled();
        var browser = Browser(app);
        var user = new TestUser(app, "Alice");
        const string redirect = Relay + Connection;
        var client = (await browser.PostJsonAsync(Api + "/register", new { redirect_uris = Relays(Connection) }, HttpStatusCode.Created)).Str("client_id");

        // It asks for all that the server's metadata lists. The callback says which app it is.
        var scopes = (await browser.GetJsonAsync(Metadata)).GetProperty("scopes_supported").EnumerateArray().Select(s => s.GetString());
        var ask = Authorize(client, string.Join(' ', scopes), redirect: redirect);
        var sent = await browser.GetAsync(ask.Replace("&resource=" + Uri.EscapeDataString(Chaox), "", StringComparison.Ordinal));
        var ticket = Request(sent.Headers.Location!);
        var preview = await Open(user, ticket);
        preview.Str("clientName").Should().Be("Gemini");
        preview.Str("redirectUri").Should().Be(redirect);
        preview.Str("resource").Should().Be(Ayrport);
        preview.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()).Should()
            .Equal("ayrport.read", "ayrport.write", "ayrport.project", "ayrport.publish", "offline_access");
        // One whose callback names no app here has to say which it wants.
        const string unknown = "user_bound_custom-mcp-1a2b3c-example_org";
        var refused = await browser.GetAsync(Authorize("jg_gemini_" + unknown, "ayrport.read", redirect: Relay + unknown)
            .Replace("&resource=" + Uri.EscapeDataString(Chaox), "", StringComparison.Ordinal));
        QueryHelpers.ParseQuery(refused.Headers.Location!.Query)["error"].ToString().Should().Be("invalid_target");

        var code = await Decide(user, ticket, preview.GetProperty("workspaces")[0].Str("id"), "ayrport.read ayrport.write offline_access", redirect);
        var issued = await Exchange(browser, client, code, resource: Ayrport, redirect: redirect);
        var refresh = issued.Str("refresh_token");
        var token = "";
        for (var turn = 0; turn < 3; turn++)
        {
            var renewed = await Refresh(browser, client, refresh);
            renewed.Str("refresh_token").Should().Be(refresh);
            renewed.Str("access_token").Should().NotBe(token);
            token = renewed.Str("access_token");
        }
        var inspected = await Service(app, "ayrport").PostJsonAsync(Inspect, new { product = "ayrport", resource = Ayrport, token }, HttpStatusCode.OK);
        inspected.Str("client_name").Should().Be("Gemini");
        inspected.Str("scope").Should().Be("ayrport.read ayrport.write offline_access");

        var narrow = await Form(browser, new()
        {
            ["client_id"] = client, ["grant_type"] = "refresh_token", ["refresh_token"] = refresh,
            ["scope"] = "ayrport.read"
        }, HttpStatusCode.OK);
        var current = await Refresh(browser, client, refresh);
        Task<JsonElement> Check(string value) => Service(app, "ayrport").PostJsonAsync(Inspect,
            new { product = "ayrport", resource = Ayrport, token = value }, HttpStatusCode.OK);
        (await Check(token)).GetProperty("active").GetBoolean().Should().BeFalse("only one access token overlaps");
        (await Check(narrow.Str("access_token"))).Str("scope").Should().Be("ayrport.read");
        app.Time.Advance(TimeSpan.FromMinutes(1));
        (await Check(narrow.Str("access_token"))).GetProperty("active").GetBoolean().Should().BeFalse();
        (await Check(current.Str("access_token"))).Str("scope").Should().Be("ayrport.read ayrport.write offline_access");

        (await user.Client.GetJsonAsync(Api + "/connections")).GetProperty("connections")[0].Str("clientName").Should().Be("Gemini");
        await Form(browser, new() { ["client_id"] = client, ["token"] = refresh }, path: "/revoke");
        await Refresh(browser, client, refresh, HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("arxtic", Arxtic)]
    [InlineData("biostox", Biostox)]
    [InlineData("xygnal", Xygnal)]
    public async Task A_refresh_during_an_agents_lapse_is_denied_but_can_resume_after_restoration(
        string product, string resource)
    {
        var settings = Settings();
        settings["Operator:Subjects:0"] = "sub-operator";
        await using var app = new AccountsApiFactory(settings, AccountsApiFactory.Catalog(c =>
            c.Products[product].Tiers["free"].Features!.Remove("agents")));
        var admin = new TestUser(app, "Operator");
        var user = new TestUser(app, "Reader");
        var workspace = (await user.MeAsync()).GetProperty("workspaces")[0].Str("id");
        Task<JsonElement> Change(string action) => admin.Client.PostJsonAsync("/api/operator/grants", new
        {
            requestId = Guid.NewGuid(), action, product, workspaceId = workspace,
            profile = action == "grant" ? "pro" : null, reason = "Access test"
        }, HttpStatusCode.OK);

        await Change("grant");
        using var browser = Browser(app);
        var client = await Register(browser);
        var scopes = product + ".read offline_access";
        var ticket = await Ticket(browser, client, scopes, resource);
        await Open(user, ticket);
        var code = await Decide(user, ticket, workspace, scopes);
        var issued = await Exchange(browser, client, code, resource: resource);
        var refresh = issued.Str("refresh_token");
        await Change("revoke");
        (await Refresh(browser, client, refresh, HttpStatusCode.BadRequest)).Str("error").Should().Be("invalid_grant");
        await Change("grant");
        var rotated = await Refresh(browser, client, refresh);
        rotated.Str("refresh_token").Should().NotBe(refresh);
        // Even during a second lapse, reuse of a spent token still revokes its family.
        await Change("revoke");
        await Refresh(browser, client, refresh, HttpStatusCode.BadRequest);
        await Change("grant");
        await Refresh(browser, client, rotated.Str("refresh_token"), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Arxtic_and_Biostox_require_the_agents_feature_and_Ayrport_free_does_not_allow_uploads()
    {
        await using var app = new AccountsApiFactory(Settings(), AccountsApiFactory.Catalog(c =>
        {
            foreach (var key in new[] { "arxtic", "biostox" })
                c.Products[key].Tiers["free"].Features!.Remove("agents");
            AccountsApiFactory.WithoutFreePublishing(c);
        }));
        var browser = Browser(app);
        var user = new TestUser(app, "Alice");
        var client = await Register(browser);
        foreach (var (resource, scopes) in new[]
                 {
                     (Arxtic, "arxtic.read offline_access"), (Biostox, "biostox.read offline_access"),
                     (Ayrport, "ayrport.read ayrport.write ayrport.project ayrport.publish")
                 })
        {
            var ticket = await Ticket(browser, client, scopes, resource);
            var preview = await Open(user, ticket);
            var workspace = preview.GetProperty("workspaces")[0];
            workspace.GetProperty("allowedScopes").EnumerateArray().Select(s => s.GetString()).Should()
                .Equal(resource == Ayrport ? new[] { "ayrport.read" } : Array.Empty<string>());
            await Approve(user, ticket, workspace.Str("id"), scopes.Split(' '),
                HttpStatusCode.BadRequest);
            if (resource == Ayrport)
                await Exchange(browser, client, await Decide(user, ticket, workspace.Str("id"), "ayrport.read"), resource: Ayrport);
        }
    }

    [Fact]
    public async Task Xygnal_is_absent_without_a_product_origin_and_never_supports_outreach()
    {
        var settings = Settings();
        settings.Remove("App:ProductLinks:xygnal:AppUrl");
        await using var app = new AccountsApiFactory(settings);
        var metadata = await Browser(app).GetJsonAsync(Metadata);
        metadata.GetProperty("scopes_supported").GetRawText().Should().NotContain("xygnal.");
        foreach (var scope in new[] { "xygnal.send", "xygnal.approve", "xygnal.contacts", "caxadia.post" })
            app.Services.GetRequiredService<ConnectorRegistry>().Permissions.AreValid("xygnal", ["xygnal.read", scope]).Should().BeFalse();
    }

    [Theory]
    [InlineData("xygnal", Xygnal, "xygnal.read xygnal.triage xygnal.drafts xygnal.outcomes", "xygnal.read")]
    [InlineData("arxtic", Arxtic, "arxtic.read arxtic.comment arxtic.suggest arxtic.apply arxtic.manage", "arxtic.read")]
    [InlineData("biostox", Biostox, "biostox.read biostox.follow biostox.views", "biostox.read biostox.follow")]
    [InlineData("ayrport", Ayrport, "ayrport.read ayrport.write ayrport.project ayrport.publish", "ayrport.read")]
    public async Task Product_permissions_are_scoped_to_one_membership_and_rechecked_after_demotion(
        string product, string resource, string requested, string viewer)
    {
        await using var setup = BillingSetup.Create(Settings());
        var app = setup.Factory;
        var owner = new TestUser(app, "Owner");
        var member = new TestUser(app, "Member");
        var team = (await owner.CreateTeamAsync("Team")).Str("id");
        await owner.AddMemberAsync(team, member);
        if (product == "ayrport")
            await setup.SubscribeAsync(owner, team, "ayrport", "team", seats: 2);
        var browser = Browser(app);
        var client = await Register(browser, Chat);
        var ticket = await Ticket(browser, client, requested, resource, Chat);
        var consent = await Open(member, ticket);
        var guide = consent.GetProperty("scopeGuide").EnumerateArray().ToArray();
        guide.Should().Contain(s => s.Str("scope") == product + ".read");
        guide.Should().OnlyContain(s => s.Str("scope").StartsWith(product + ".") && s.Str("label").Length > 0);
        var code = await Decide(member, ticket, team, requested, Chat);
        var tokens = await Exchange(browser, client, code, resource: resource, redirect: Chat);
        var req = new { product, resource, token = tokens.Str("access_token") };
        var service = Service(app, product);
        var active = await service.PostJsonAsync(Inspect, req, HttpStatusCode.OK);
        active.Str("scope").Should().Be(requested);
        active.GetProperty("workspace").Str("id").Should().Be(team);
        active.GetProperty("workspace").GetProperty("products").EnumerateObject().Select(p => p.Name).Should().Equal(product);
        await service.ExchangeAsync("connection", [("lab-east", product), ("https://app.example.org/mcp", resource), (ExampleToken, req.token)]);
        await Service(app, product == "ayrport" ? "arxtic" : "ayrport").PostJsonAsync(Inspect, req, HttpStatusCode.Forbidden);

        var memberRoute = $"/api/workspaces/{team}/members/{await member.AccountIdAsync()}";
        await owner.Client.PatchJsonAsync(memberRoute, new { role = "viewer" }, HttpStatusCode.OK);
        // The connection keeps what a Viewer may do; the rest is paused until the role allows it again.
        var demoted = await service.PostJsonAsync(Inspect, req, HttpStatusCode.OK);
        demoted.GetProperty("active").GetBoolean().Should().BeTrue();
        demoted.Str("scope").Should().Be(viewer);
        var listed = (await member.Client.GetJsonAsync("/api/oauth/connections")).GetProperty("connections")[0];
        listed.GetProperty("pausedScopes").EnumerateArray().Select(s => s.GetString()).Should()
            .Equal(requested.Split(' ').Except(viewer.Split(' ')));
        await owner.Client.PatchJsonAsync(memberRoute, new { role = "member" }, HttpStatusCode.OK);
        (await service.PostJsonAsync(Inspect, req, HttpStatusCode.OK)).Str("scope").Should().Be(requested);
        await owner.Client.PatchJsonAsync(memberRoute, new { role = "viewer" }, HttpStatusCode.OK);
        ticket = await Ticket(browser, client, requested, resource, Chat);
        var preview = await Open(member, ticket);
        var workspace = preview.GetProperty("workspaces").EnumerateArray().Single(w => w.Str("id") == team);
        workspace.GetProperty("allowedScopes").EnumerateArray().Select(s => s.GetString()).Should().Equal(viewer.Split(' '));
        await Approve(member, ticket, team, requested.Split(' '),
            HttpStatusCode.BadRequest);
        code = await Decide(member, ticket, team, viewer, Chat);
        tokens = await Exchange(browser, client, code, resource: resource, redirect: Chat);
        (await service.PostJsonAsync(Inspect, req with { token = tokens.Str("access_token") }, HttpStatusCode.OK)).Str("scope").Should().Be(viewer);
    }

    [Fact]
    public async Task Consent_requires_preview_by_same_account_and_single_use_denial_or_approval()
    {
        await using var app = Enabled();
        var browser = Browser(app);
        var user = new TestUser(app, "Alice");
        var other = new TestUser(app, "Bob");
        var client = await Register(browser);
        var ticket = await Ticket(browser, client, Offline + " offline_access");
        await Deny(user, ticket, HttpStatusCode.NotFound);
        await browser.PostJsonAsync(Api + "/requests/open", new { request = ticket }, HttpStatusCode.Unauthorized);
        foreach (var unknown in new[] { null, "", "short", ticket + "a", new string('a', 43) })
        {
            await Open(user, unknown, HttpStatusCode.NotFound);
            await Deny(user, unknown, HttpStatusCode.NotFound);
        }
        var preview = await Open(user, ticket);
        preview.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()).Should().Equal(Offline.Split(' '));
        preview.Str("redirectUri").Should().Be(Claude);
        preview.Str("redirectHost").Should().Be("claude.ai");
        await Open(other, ticket, HttpStatusCode.NotFound);
        await Deny(other, ticket, HttpStatusCode.NotFound);
        var workspaceId = preview.GetProperty("workspaces")[0].Str("id");
        foreach (var extra in new[] { "chaox.source", "chaox.run", "caxadia.post" })
            await Approve(user, ticket, workspaceId, new[] { "chaox.read", extra }, HttpStatusCode.BadRequest);
        var denial = await Deny(user, ticket, HttpStatusCode.OK);
        denial.Str("redirectUrl").Should().StartWith(Claude + "?error=access_denied&").And.Contain("&iss=");
        await Open(user, ticket, HttpStatusCode.NotFound);

        ticket = await Ticket(browser, client);
        await Open(user, ticket);
        app.Time.Advance(TimeSpan.FromMinutes(10));
        await Deny(user, ticket, HttpStatusCode.NotFound);
        var code = await Code(user, browser, client);
        app.Time.Advance(TimeSpan.FromSeconds(61));
        await Exchange(browser, client, code, HttpStatusCode.BadRequest);
        (await app.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new PruneExpiredConnectorsCommand(100))))
            .Should().Be(2);
    }

    [Fact]
    public async Task Pkce_binds_code_to_client_redirect_and_resource_and_replay_revokes_family()
    {
        await using var app = Enabled();
        var browser = Browser(app);
        var user = new TestUser(app, "Alice");
        var client = await Register(browser);
        var code = await Code(user, browser, client);
        await Exchange(browser, client, code, HttpStatusCode.BadRequest, verifier: Verifier + "Z");
        await Exchange(browser, client, code, HttpStatusCode.BadRequest, redirect: Chat);
        await Exchange(browser, client, code, HttpStatusCode.BadRequest, resource: Caxadia);
        await Exchange(browser, await Register(browser, Chat), code, HttpStatusCode.BadRequest, redirect: Chat);
        var issued = await Exchange(browser, client, code);
        var access = issued.Str("access_token");
        access.Should().StartWith("jgmcp_");
        issued.GetProperty("expires_in").GetInt32().Should().Be(600);
        issued.Str("scope").Should().Be(Offline);
        (await Active(Service(app), access)).Should().BeTrue();
        (await app.ClientFor(access).GetAsync("/api/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        await Exchange(browser, client, code, HttpStatusCode.BadRequest);
        (await Active(Service(app), access)).Should().BeFalse();
        await Refresh(browser, client, issued.Str("refresh_token"), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Introspection_and_review_bind_immediately_to_one_membership_client_account_and_product()
    {
        await using var app = Enabled();
        var browser = Browser(app);
        var user = new TestUser(app, "Alice");
        var other = new TestUser(app, "Bob");
        var team = await user.CreateTeamAsync("Team");
        var client = await Register(browser);
        var code = await Code(user, browser, client, workspace: team.Str("id"));
        var issued = await Exchange(browser, client, code);
        var token = issued.Str("access_token");
        var req = new { product = "chaox", token, resource = Chaox };
        await user.Client.PostJsonAsync(Inspect, req, HttpStatusCode.Unauthorized);
        (await Service(app, "caxadia").PostJsonAsync(Inspect, req, HttpStatusCode.Forbidden)).Code().Should().Be("product-mismatch");
        var service = Service(app);
        (await service.PostJsonAsync(Inspect, req with { product = " " }, HttpStatusCode.BadRequest)).Code().Should().Be("product-required");
        // Like every /v1 API, the product is trimmed and compared ignoring case.
        (await service.PostJsonAsync(Inspect, req with { product = " Chaox " }, HttpStatusCode.OK))
            .GetProperty("active").GetBoolean().Should().BeTrue();
        var result = await service.PostJsonAsync(Inspect, req, HttpStatusCode.OK);
        result.Str("client_id").Should().Be(client);
        result.Str("client_name").Should().Be("Claude");
        result.Str("sub").Should().Be(user.Sub);
        result.Str("aud").Should().Be(Chaox);
        result.Str("scope").Should().Be(Offline);
        var membership = result.GetProperty("workspace");
        membership.Str("id").Should().Be(team.Str("id"));
        membership.GetProperty("products").EnumerateObject().Select(p => p.Name).Should().Equal("chaox");
        membership.GetProperty("products").GetProperty("chaox").Str("tier").Should().Be("free");
        var connectionId = result.Str("connection_id");
        var review = new { product = "chaox", connectionId, sub = user.Sub, resource = Chaox };
        foreach (var invalid in new object[] { req with { resource = Caxadia }, review with { sub = other.Sub },
                     new { product = "chaox", connectionId, token, resource = Chaox }, req with { token = issued.Str("refresh_token") } })
            (await service.PostJsonAsync(Inspect, invalid, HttpStatusCode.OK)).GetProperty("active").GetBoolean().Should().BeFalse();

        var list = await user.Client.GetJsonAsync(Api + "/connections");
        list.GetProperty("connections")[0].Str("id").Should().Be(connectionId);
        list.GetRawText().Should().NotContain(token).And.NotContain("Hash").And.NotContain(issued.Str("refresh_token"));
        await other.Client.DeleteAsync(Api + "/connections/" + connectionId, HttpStatusCode.NoContent);
        app.Time.Advance(TimeSpan.FromMinutes(11));
        (await Active(service, token)).Should().BeFalse();
        (await service.PostJsonAsync(Inspect, review, HttpStatusCode.OK)).GetProperty("active").GetBoolean().Should().BeTrue();
        await user.Client.DeleteAsync(Api + "/connections/" + connectionId, HttpStatusCode.NoContent);
        (await service.PostJsonAsync(Inspect, review, HttpStatusCode.OK)).GetProperty("active").GetBoolean().Should().BeFalse();
        await Refresh(browser, client, issued.Str("refresh_token"), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Refresh_can_narrow_the_access_token_without_changing_consent()
    {
        await using var app = Enabled();
        var user = new TestUser(app, "Alice");
        var browser = Browser(app);
        var client = await Register(browser);
        var issued = await Exchange(browser, client, await Code(user, browser, client));
        Task<JsonElement> WithScope(string scope, HttpStatusCode expected) =>
            Form(browser, new()
            {
                ["client_id"] = client, ["grant_type"] = "refresh_token", ["refresh_token"] = issued.Str("refresh_token"),
                ["scope"] = scope
            }, expected);
        await WithScope("chaox.read arxtic.read", HttpStatusCode.BadRequest);
        var reduced = await WithScope("chaox.read", HttpStatusCode.OK);
        reduced.Str("scope").Should().Be("chaox.read");
        var inspected = await Service(app).PostJsonAsync(Inspect,
            new { product = "chaox", resource = Chaox, token = reduced.Str("access_token") }, HttpStatusCode.OK);
        inspected.Str("scope").Should().Be("chaox.read");
        (await Refresh(browser, client, reduced.Str("refresh_token"))).Str("scope").Should().Be(Offline);
    }

    [Fact]
    public async Task Refresh_rotates_spent_refresh_revokes_and_absolute_lifetime_never_slides()
    {
        await using var app = Enabled();
        var user = new TestUser(app, "Alice");
        var browser = Browser(app);
        var client = await Register(browser);
        var issued = await Exchange(browser, client, await Code(user, browser, client));
        var rotated = await Refresh(browser, client, issued.Str("refresh_token"));
        var service = Service(app);
        (await Active(service, issued.Str("access_token"))).Should().BeFalse();
        rotated.Str("refresh_token").Should().NotBe(issued.Str("refresh_token"));
        (await Active(service, rotated.Str("access_token"))).Should().BeTrue();
        await Refresh(browser, client, issued.Str("refresh_token"), HttpStatusCode.BadRequest);
        (await Active(service, rotated.Str("access_token"))).Should().BeFalse();
        await Refresh(browser, client, rotated.Str("refresh_token"), HttpStatusCode.BadRequest);

        issued = await Exchange(browser, client, await Code(user, browser, client));
        app.Time.Advance(TimeSpan.FromDays(30) - TimeSpan.FromMinutes(1));
        rotated = await Refresh(browser, client, issued.Str("refresh_token"));
        rotated.GetProperty("expires_in").GetInt32().Should().Be(60);
        app.Time.Advance(TimeSpan.FromMinutes(1));
        (await Active(service, rotated.Str("access_token"))).Should().BeFalse();
        await Refresh(browser, client, rotated.Str("refresh_token"), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Role_changes_and_membership_removal_take_effect_without_waiting_for_token_expiry()
    {
        await using var app = Enabled();
        var owner = new TestUser(app, "Owner");
        var member = new TestUser(app, "Member");
        var team = (await owner.CreateTeamAsync("Team")).Str("id");
        await owner.AddMemberAsync(team, member);
        var browser = Browser(app);
        var client = await Register(browser);
        var code = await Code(member, browser, client, workspace: team);
        var tokens = await Exchange(browser, client, code);
        var memberRoute = $"/api/workspaces/{team}/members/{await member.AccountIdAsync()}";
        var service = Service(app);
        (await Active(service, tokens.Str("access_token"))).Should().BeTrue();
        await owner.Client.PatchJsonAsync(memberRoute, new { role = "viewer" }, HttpStatusCode.OK);
        (await service.PostJsonAsync(Inspect, new { product = "chaox", resource = Chaox, token = tokens.Str("access_token") },
            HttpStatusCode.OK)).Str("scope").Should().Be("chaox.read offline_access", "chaox.write is paused for a Viewer");
        var refreshed = await Refresh(browser, client, tokens.Str("refresh_token"), HttpStatusCode.OK);
        refreshed.Str("scope").Should().Be(Offline, "the grant keeps what was approved");
        var path = await Ticket(browser, client);
        var preview = await Open(member, path);
        var ws = preview.GetProperty("workspaces").EnumerateArray().Single(w => w.Str("id") == team);
        ws.GetProperty("allowedScopes").EnumerateArray().Select(s => s.GetString()).Should().Equal("chaox.read", "offline_access");
        await Approve(member, path, team, Offline.Split(' '), HttpStatusCode.BadRequest);
        var read = await Exchange(browser, client, await Decide(member, path, team, "chaox.read"));
        read.TryGetProperty("refresh_token", out _).Should().BeFalse();
        (await Active(service, read.Str("access_token"))).Should().BeTrue();
        await owner.Client.DeleteAsync(memberRoute, HttpStatusCode.NoContent);
        await owner.AddMemberAsync(team, member);
        (await Active(service, read.Str("access_token"))).Should().BeFalse();
        (await Active(service, refreshed.Str("access_token"))).Should().BeFalse();
        await Refresh(browser, client, refreshed.Str("refresh_token"), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ChatGPT_Caxadia_personal_publishing_is_opt_in_and_team_plan_gated()
    {
        await using var app = new AccountsApiFactory(Settings(),
            AccountsApiFactory.Catalog(c => c.Products["caxadia"].Tiers["free"].Features!.Remove("team_publishing")));
        var user = new TestUser(app, "Alice");
        var team = (await user.CreateTeamAsync("Team")).Str("id");
        var browser = Browser(app);
        var client = await Register(browser, Chat);
        const string requested = "caxadia.read caxadia.drafts caxadia.post offline_access";
        var ticket = await Ticket(browser, client, requested, Caxadia, Chat);
        var preview = await Open(user, ticket);
        var workspaces = preview.GetProperty("workspaces").EnumerateArray().ToList();
        var personal = workspaces.Single(w => w.Str("kind") == "personal");
        personal.GetProperty("allowedScopes").EnumerateArray().Select(s => s.GetString()).Should().Equal(requested.Split(' '));
        workspaces.Single(w => w.Str("id") == team).GetProperty("allowedScopes").EnumerateArray()
            .Select(s => s.GetString()).Should().Equal("caxadia.read", "offline_access");
        await Approve(user, ticket, team, requested.Split(' '), HttpStatusCode.BadRequest);
        var code = await Decide(user, ticket, personal.Str("id"), "caxadia.read caxadia.post", Chat);
        await Deny(user, ticket, HttpStatusCode.NotFound);
        var tokens = await Exchange(browser, client, code, resource: Caxadia, redirect: Chat);
        var token = tokens.Str("access_token");
        tokens.TryGetProperty("refresh_token", out _).Should().BeFalse();
        var req = new { product = "caxadia", resource = Caxadia, token };
        var service = Service(app, "caxadia");
        (await service.PostJsonAsync(Inspect, req, HttpStatusCode.OK)).Str("scope").Should().Be("caxadia.read caxadia.post");
        (await Active(Service(app), token)).Should().BeFalse();
        await Form(browser, new() { ["client_id"] = await Register(browser), ["token"] = token }, path: "/revoke");
        (await service.PostJsonAsync(Inspect, req, HttpStatusCode.OK)).GetProperty("active").GetBoolean().Should().BeTrue();
        await Form(browser, new() { ["client_id"] = client, ["token"] = token }, path: "/revoke");
        await Form(browser, new() { ["client_id"] = client, ["token"] = token }, path: "/revoke");
        (await service.PostJsonAsync(Inspect, req, HttpStatusCode.OK)).GetProperty("active").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Export_omits_credentials_and_deleting_a_workspace_or_account_revokes_its_connections()
    {
        await using var app = Enabled();
        var user = new TestUser(app, "Alice");
        var team = (await user.CreateTeamAsync("Team")).Str("id");
        var browser = Browser(app);
        var client = await Register(browser);
        var personal = await Exchange(browser, client, await Code(user, browser, client));
        var shared = await Exchange(browser, client, await Code(user, browser, client, workspace: team));
        var exported = (await user.Client.GetJsonAsync("/api/account/export")).GetProperty("connections");
        exported.GetArrayLength().Should().Be(2);
        exported.GetRawText().Should().Contain("Claude").And.NotContain("Hash")
            .And.NotContain(personal.Str("access_token")).And.NotContain(shared.Str("refresh_token"));
        // The persistence layer revokes these in the soft-delete transaction, even while
        // membership rows remain. A failed introspection alone does not prove removal.
        Task CheckStored(int expected) => app.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            (await db.ConnectorGrants.CountAsync()).Should().Be(expected);
            (await db.ConnectorRefreshes.CountAsync()).Should().Be(expected);
        });
        await CheckStored(2);
        await user.Client.DeleteAsync("/api/workspaces/" + team, HttpStatusCode.NoContent);
        await CheckStored(1);
        (await Active(Service(app), shared.Str("access_token"))).Should().BeFalse();
        (await Active(Service(app), personal.Str("access_token"))).Should().BeTrue();
        await user.Client.PostJsonAsync("/api/account/delete", new { confirmation = user.Email }, HttpStatusCode.NoContent);
        await CheckStored(0);
        (await Active(Service(app), personal.Str("access_token"))).Should().BeFalse();
        await Refresh(browser, client, personal.Str("refresh_token"), HttpStatusCode.BadRequest);
    }

    [PostgresFact]
    public async Task Postgres_parallel_exchanges_and_refreshes_cannot_double_issue_or_escape_replay_revocation()
    {
        await using var database = TemporaryDatabase.Create();
        await using var app = Enabled(database.ConnectionString);
        var user = new TestUser(app, "Alice");
        var browser = Browser(app);
        var client = await Register(browser);
        var code = await Code(user, browser, client);
        var codes = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => browser.PostAsync(Api + "/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = client, ["grant_type"] = "authorization_code", ["code"] = code,
                ["code_verifier"] = Verifier, ["redirect_uri"] = Claude, ["resource"] = Chaox
            }))));
        codes.Count(c => c.StatusCode == HttpStatusCode.OK).Should().Be(1);
        codes.Count(c => c.StatusCode == HttpStatusCode.BadRequest).Should().Be(2);
        var winner = await ApiExtensions.ReadAsync(codes.Single(c => c.IsSuccessStatusCode), HttpStatusCode.OK);
        (await Active(Service(app), winner.Str("access_token"))).Should().BeFalse();

        var issued = await Exchange(browser, client, await Code(user, browser, client));
        (await database.ScalarAsync("""SELECT count(*) FROM "ConnectorGrants" WHERE length("AccessHash") = 64 AND "TicketHash" IS NULL AND "State" IS NULL"""))
            .Should().Be(1);
        (await database.ScalarAsync("""SELECT count(*) FROM "ConnectorRefreshes" WHERE length("Hash") = 64""")).Should().Be(1);
        var rotated = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => browser.PostAsync(Api + "/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = client, ["grant_type"] = "refresh_token", ["refresh_token"] = issued.Str("refresh_token")
            }))));
        rotated.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
        rotated.Count(r => r.StatusCode == HttpStatusCode.BadRequest).Should().Be(2);
        (await database.ScalarAsync("""SELECT count(*) FROM "ConnectorGrants" """)).Should().Be(0);
        (await database.ScalarAsync("""SELECT count(*) FROM "ConnectorRefreshes" """)).Should().Be(0);
    }

    [PostgresFact]
    public async Task Postgres_servers_of_Gemini_can_renew_at_the_same_moment_with_the_token_they_share()
    {
        await using var database = TemporaryDatabase.Create();
        await using var app = Enabled(database.ConnectionString);
        var user = new TestUser(app, "Alice");
        var browser = Browser(app);
        const string redirect = Relay + Connection, scopes = "ayrport.read offline_access";
        const string client = "jg_gemini_" + Connection;
        var ticket = await Ticket(browser, client, scopes, Ayrport, redirect);
        var workspace = (await Open(user, ticket)).GetProperty("workspaces")[0].Str("id");
        var issued = await Exchange(browser, client, await Decide(user, ticket, workspace, scopes, redirect), resource: Ayrport, redirect: redirect);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Refresh(browser, client, issued.Str("refresh_token"))));
        var pair = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Refresh(browser, client, issued.Str("refresh_token"))));
        foreach (var renewal in pair)
        {
            var inspected = await Service(app, "ayrport").PostJsonAsync(Inspect,
                new { product = "ayrport", resource = Ayrport, token = renewal.Str("access_token") }, HttpStatusCode.OK);
            inspected.GetProperty("active").GetBoolean().Should().BeTrue();
        }
        (await database.ScalarAsync("""SELECT count(*) FROM "ConnectorRefreshes" WHERE NOT "Spent" """)).Should().Be(1);
    }

    /// <summary>A rotation that finishes between another request's reads must not leave two working refresh tokens.</summary>
    [PostgresFact]
    public async Task Postgres_a_refresh_token_read_before_a_parallel_rotation_counts_as_spent()
    {
        await using var database = TemporaryDatabase.Create();
        var reads = new HoldFirstRefreshRead();
        await using var app = new AccountsApiFactory(Settings(), services =>
            services.ConfigureDbContext<AccountsDbContext>(options => options.AddInterceptors(reads)), database.ConnectionString);
        var user = new TestUser(app, "Alice");
        var browser = Browser(app);
        var client = await Register(browser);
        var issued = await Exchange(browser, client, await Code(user, browser, client));

        var late = Refresh(browser, client, issued.Str("refresh_token"), HttpStatusCode.BadRequest);
        await reads.Done.WaitAsync(TimeSpan.FromSeconds(30));
        await Refresh(browser, client, issued.Str("refresh_token"));
        reads.Continue();
        await late;

        (await database.ScalarAsync("""SELECT count(*) FROM "ConnectorGrants" """)).Should().Be(0);
    }

    private sealed class HoldFirstRefreshRead : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _continue = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Done => _done.Task;

        public void Continue() => _continue.SetResult();

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (eventData.CommandSource == CommandSource.LinqQuery && command.CommandText.Contains("ConnectorRefreshes") && _done.TrySetResult())
                await _continue.Task.WaitAsync(cancellationToken);
            return result;
        }
    }
}
