using System.Net;
using Accounts.Api.Auth;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Accounts.Tests.Api;

/// <summary>
/// <c>/v1</c> answers only requests whose target, as received, is under <c>/v1</c>. Kestrel removes dot segments
/// before routing (<c>/api/../v1/x</c> and <c>/api/%2e%2e/v1/x</c> route to <c>/v1/x</c>), and HttpClient's
/// <see cref="Uri"/> removes them before sending, so these requests are built the way Kestrel hands them to the app:
/// the routed path normalized, <see cref="IHttpRequestFeature.RawTarget"/> as the client sent it.
/// </summary>
public class ServiceApiPathGuardTests
{
    private static async Task<HttpContext> SendAsync(
        AccountsApiFactory factory, string method, string path, string query, string rawTarget, string? token)
    {
        var context = await factory.Server.SendAsync(c =>
        {
            c.Request.Method = method;
            c.Request.Path = path;
            c.Request.QueryString = new QueryString(query);
            c.Features.Get<IHttpRequestFeature>()!.RawTarget = rawTarget;
            if (token is not null)
                c.Request.Headers.Authorization = $"Bearer {token}";
        });
        return context;
    }

    [Theory]
    [InlineData("/api/../v1/workspaces/{0}?product=caxadia")]
    [InlineData("/api/%2e%2e/v1/workspaces/{0}?product=caxadia")]
    [InlineData("/api/%2E%2E/v1/workspaces/{0}?product=caxadia")]
    [InlineData("/api/./../v1/workspaces/{0}?product=caxadia")]
    public async Task ATraversalFromTheApiPrefix_IsNotFound_EvenWithAValidServiceToken(string target)
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var token = TestTokens.Service("caxadia-service");

        var refused = await SendAsync(factory, "GET", $"/v1/workspaces/{personal}", "?product=caxadia", string.Format(target, personal), token);
        refused.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        (await SendAsync(factory, "GET", $"/v1/workspaces/{personal}", "?product=caxadia", string.Format(target, personal), null))
            .Response.StatusCode.Should().Be(StatusCodes.Status404NotFound, "not 401: the route isn't there for this request");

        // The same request asking for /v1 itself is answered.
        (await SendAsync(factory, "GET", $"/v1/workspaces/{personal}", "?product=caxadia", $"/v1/workspaces/{personal}?product=caxadia", token))
            .Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task TheUsageApi_IsGuardedToo()
    {
        await using var factory = new AccountsApiFactory();
        var token = TestTokens.Service("chaox-service");

        (await SendAsync(factory, "POST", "/v1/usage/reservations", "", "/api/%2e%2e/v1/usage/reservations", token))
            .Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        (await SendAsync(factory, "POST", "/v1/usage/reservations", "", "/v1/usage/reservations", token))
            .Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest, "it reached the endpoint, which wants a body");
    }

    [Fact]
    public async Task TheEntitlementApi_IsGuardedToo()
    {
        await using var factory = new AccountsApiFactory();
        var token = TestTokens.Service("ayrport-service");

        (await SendAsync(factory, "GET", "/v1/entitlements/events", "?after=0", "/api/../v1/entitlements/events?after=0", token))
            .Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        (await SendAsync(factory, "GET", "/v1/entitlements/events", "?after=0", "/api/%2e%2e/v1/entitlements/events?after=0", token))
            .Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        (await SendAsync(factory, "GET", "/v1/entitlements/events", "?after=0", "/v1/entitlements/events?after=0", token))
            .Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task TheServiceApi_AnswersItsOwnPaths_AndTheAccountCenterApiIsUnaffected()
    {
        await using var factory = new AccountsApiFactory();
        var owner = new TestUser(factory, "Owner");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var caxadia = factory.ClientFor(TestTokens.Service("caxadia-service"));

        // Through HttpClient: the target is the path it sent.
        (await caxadia.GetAsync($"/v1/workspaces/{personal}?product=caxadia")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await caxadia.GetAsync($"/V1/workspaces/{personal}?product=caxadia")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await owner.Client.GetAsync("/api/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        // An absolute-form target (through a forward proxy) is judged by its path.
        var token = TestTokens.Service("caxadia-service");
        (await SendAsync(factory, "GET", $"/v1/workspaces/{personal}", "?product=caxadia",
            $"http://accounts-api:8080/v1/workspaces/{personal}?product=caxadia", token)).Response.StatusCode.Should().Be(StatusCodes.Status200OK);

        // /api requests aren't looked at, whatever their target.
        var user = TestTokens.User(owner.Sub, owner.Email, true, owner.Name, "owner");
        (await SendAsync(factory, "GET", "/api/me", "", "/api/me", user)).Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        (await SendAsync(factory, "GET", "/api/me", "", "/v1/../api/me", user)).Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("/v1", true)]
    [InlineData("/v1?product=caxadia", true)]
    [InlineData("/v1/workspaces/ws_x", true)]
    [InlineData("/V1/Workspaces/ws_x", true)]
    [InlineData("/v1/usage/reservations?x=/api", true)]
    [InlineData("http://accounts-api:8080/v1/usage/reservations", true)]
    [InlineData("HTTPS://accounts-api/v1", true)]
    [InlineData("http://accounts-api", false)]
    [InlineData("http://accounts-api/api/../v1/x", false)]
    [InlineData("/v10/workspaces", false)]
    [InlineData("/v1x", false)]
    [InlineData("/api/../v1/workspaces/ws_x", false)]
    [InlineData("/api/%2e%2e/v1/workspaces/ws_x", false)]
    [InlineData("/./v1/workspaces/ws_x", false)]
    [InlineData("//v1/workspaces/ws_x", false)]
    [InlineData("/%76%31/workspaces/ws_x", false)]
    [InlineData("/api/x?then=/v1/", false)]
    [InlineData("*", false)]
    public void TheTarget_MustAskForV1Itself(string? rawTarget, bool allowed) =>
        ServiceApiPathGuard.AsksForServiceApi(rawTarget).Should().Be(allowed);

    [Fact]
    public async Task HealthProbesAreDirectOnly()
    {
        await using var factory = new AccountsApiFactory();
        const string path = "/health/live";
        (await SendAsync(factory, "GET", path, "", path, null)).Response.StatusCode.Should().Be(200);
        (await SendAsync(factory, "GET", path, "", "/api/../health/live", null)).Response.StatusCode.Should().Be(404);
    }
}
