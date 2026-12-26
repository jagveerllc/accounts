using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Accounts.Application.ClaimSync;
using Accounts.Infrastructure.Keycloak;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Accounts.Tests.ClaimSync;

public class KeycloakClaimWriterTests
{
    internal const string Sub = "4f1c0a6e-1111-2222-3333-444455556666";
    private const string UserUrl = "http://keycloak:8080/admin/realms/jagveer/users/" + Sub;
    internal const string TokenUrl = "http://keycloak:8080/realms/jagveer/protocol/openid-connect/token";

    private static readonly string ExistingUser = """
        {"id":"4f1c0a6e-1111-2222-3333-444455556666","username":"ada","email":"ada@example.com","enabled":true,
         "firstName":"Ada","lastName":"Lovelace","emailVerified":true,"requiredActions":["UPDATE_PASSWORD"],
         "attributes":{"locale":["en"],"department":["research","ops"],"workspaces_arxtic":["[]"],"workspaces_chaox":["[]"]}}
        """;

    internal static (KeycloakClaimWriter Writer, FakeHttpMessageHandler Http) Create(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var http = new FakeHttpMessageHandler(respond);
        var options = Options.Create(new KeycloakOptions
        {
            BaseUrl = "http://keycloak:8080",
            Realm = "jagveer",
            ClientId = "accounts-admin",
            ClientSecret = "s3cret"
        });
        var admin = new KeycloakAdminClient(new HttpClient(http), options, new KeycloakTokenCache(),
            new FakeTimeProvider(DateTimeOffset.UtcNow), NullLogger<KeycloakAdminClient>.Instance);
        return (new KeycloakClaimWriter(admin), http);
    }

    internal static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    internal static HttpResponseMessage Default(HttpRequestMessage request) => request switch
    {
        { Method.Method: "POST" } when request.RequestUri!.ToString() == TokenUrl =>
            Json(HttpStatusCode.OK, """{"access_token":"admin-token","expires_in":300}"""),
        { Method.Method: "GET" } => Json(HttpStatusCode.OK, ExistingUser),
        { Method.Method: "PUT" } => new HttpResponseMessage(HttpStatusCode.NoContent),
        _ => new HttpResponseMessage(HttpStatusCode.BadRequest)
    };

    private static Dictionary<string, string> Claims(string arxtic, string chaox = "[]") =>
        new() { ["arxtic"] = arxtic, ["chaox"] = chaox };

    [Fact]
    public async Task Write_MergesTheProductAttributes_AndPutsOnlyProfileFieldsAndAttributes()
    {
        var (writer, http) = Create(Default);
        const string claim = """[{"id":"ws_1","slug":"ada","name":"Personal","kind":"personal","role":"owner","products":{}}]""";

        (await writer.WriteAsync(Sub, Claims(claim), default)).Should().Be(ClaimWriteResult.Written);

        http.Requests.Select(r => $"{r.Method} {r.RequestUri}").Should().Equal($"POST {TokenUrl}", $"GET {UserUrl}", $"GET {UserUrl}", $"PUT {UserUrl}");
        http.RequestBodies[0].Should().Contain("grant_type=client_credentials").And.Contain("client_id=accounts-admin").And.Contain("client_secret=s3cret");
        http.Requests[1].Headers.Authorization!.ToString().Should().Be("Bearer admin-token");
        http.Requests[3].Headers.Authorization!.ToString().Should().Be("Bearer admin-token");

        var put = JsonNode.Parse(http.RequestBodies[3])!.AsObject();
        // Keycloak requires the user-profile fields with an attributes map; nothing else is sent, so a change to
        // emailVerified, enabled or requiredActions between the GET and the PUT isn't undone.
        put.Select(p => p.Key).Should().BeEquivalentTo(["username", "email", "firstName", "lastName", "attributes"]);
        put["username"]!.GetValue<string>().Should().Be("ada");
        put["lastName"]!.GetValue<string>().Should().Be("Lovelace");
        var attributes = put["attributes"]!.AsObject();
        attributes["locale"]!.AsArray().Select(v => v!.GetValue<string>()).Should().Equal("en");
        attributes["department"]!.AsArray().Select(v => v!.GetValue<string>()).Should().Equal("research", "ops");
        attributes["workspaces_arxtic"]!.AsArray().Select(v => v!.GetValue<string>()).Should().Equal(claim);
        attributes["workspaces_chaox"]!.AsArray().Select(v => v!.GetValue<string>()).Should().Equal("[]");
    }

    [Fact]
    public async Task Write_SkipsThePut_WhenTheValueIsAlreadyThere_AndReusesTheToken()
    {
        var (writer, http) = Create(Default);

        (await writer.WriteAsync(Sub, Claims("[]"), default)).Should().Be(ClaimWriteResult.Unchanged);
        (await writer.WriteAsync(Sub, Claims("[]"), default)).Should().Be(ClaimWriteResult.Unchanged);

        http.Requests.Select(r => r.Method.Method).Should().Equal("POST", "GET", "GET");
    }

    [Fact]
    public async Task Write_AddsAttributes_WhenTheUserHasNone()
    {
        var (writer, http) = Create(request => request.Method == HttpMethod.Get
            ? Json(HttpStatusCode.OK, """{"id":"x","username":"ada"}""")
            : Default(request));

        await writer.WriteAsync(Sub, Claims("[]"), default);

        JsonNode.Parse(http.RequestBodies[3])!["attributes"]!["workspaces_arxtic"]![0]!.GetValue<string>().Should().Be("[]");
    }

    [Theory]
    [InlineData("email", "\"ada@new.example.com\"")]
    [InlineData("emailVerified", "false")]
    [InlineData("firstName", "\"Augusta\"")]
    [InlineData("lastName", "\"King\"")]
    [InlineData("username", "\"augusta\"")]
    public async Task Write_SkipsThePut_WhenTheProfileChangedBetweenTheReads(string field, string value)
    {
        var gets = 0;
        var (writer, http) = Create(request =>
        {
            if (request.Method != HttpMethod.Get)
                return Default(request);
            if (gets++ == 0)
                return Json(HttpStatusCode.OK, ExistingUser);
            var changed = JsonNode.Parse(ExistingUser)!.AsObject();
            changed[field] = JsonNode.Parse(value);
            return Json(HttpStatusCode.OK, changed.ToJsonString());
        });

        (await writer.WriteAsync(Sub, Claims("[1]"), default)).Should().Be(ClaimWriteResult.Retry);

        http.Requests.Select(r => r.Method.Method).Should().Equal("POST", "GET", "GET");
    }

    [Fact]
    public async Task Write_BuildsThePutFromTheSecondRead()
    {
        var gets = 0;
        var (writer, http) = Create(request =>
        {
            if (request.Method != HttpMethod.Get)
                return Default(request);
            if (gets++ == 0)
                return Json(HttpStatusCode.OK, ExistingUser);
            var changed = JsonNode.Parse(ExistingUser)!.AsObject();
            changed["attributes"]!["locale"] = new JsonArray("de");
            return Json(HttpStatusCode.OK, changed.ToJsonString());
        });

        (await writer.WriteAsync(Sub, Claims("[1]"), default)).Should().Be(ClaimWriteResult.Written);

        var attributes = JsonNode.Parse(http.RequestBodies[3])!["attributes"]!;
        attributes["locale"]![0]!.GetValue<string>().Should().Be("de", "an attribute changed since the first read is kept");
        attributes["workspaces_arxtic"]![0]!.GetValue<string>().Should().Be("[1]");
    }

    [Fact]
    public async Task Write_ReportsMissingUsers_WithoutThrowing()
    {
        var (writer, _) = Create(request => request.Method == HttpMethod.Get
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : Default(request));

        (await writer.WriteAsync(Sub, Claims("[]"), default)).Should().Be(ClaimWriteResult.UserNotFound);
    }

    [Fact]
    public async Task Write_RefreshesTheTokenOnceAfterA401()
    {
        var gets = 0;
        var (writer, http) = Create(request =>
            request.Method == HttpMethod.Get && gets++ == 0 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : Default(request));

        (await writer.WriteAsync(Sub, Claims("[1]"), default)).Should().Be(ClaimWriteResult.Written);

        http.Requests.Select(r => r.Method.Method).Should().Equal("POST", "GET", "POST", "GET", "GET", "PUT");
    }

    [Fact]
    public async Task Write_ThrowsOnErrors_SoTheOutboxRetries()
    {
        var (writer, _) = Create(request => request.Method == HttpMethod.Put
            ? Json(HttpStatusCode.BadRequest, """{"errorMessage":"error-user-attribute-read-only"}""")
            : Default(request));

        var error = await writer.Invoking(w => w.WriteAsync(Sub, Claims("[1]"), default)).Should().ThrowAsync<HttpRequestException>();
        error.Which.Message.Should().Contain("HTTP 400").And.Contain("error-user-attribute-read-only");
        error.Which.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task TokenFailures_AreNotCached()
    {
        var tokenCalls = 0;
        var (writer, _) = Create(request => request.RequestUri!.ToString() == TokenUrl && tokenCalls++ == 0
            ? Json(HttpStatusCode.ServiceUnavailable, "{}")
            : Default(request));

        await writer.Invoking(w => w.WriteAsync(Sub, Claims("[1]"), default)).Should().ThrowAsync<HttpRequestException>();
        (await writer.WriteAsync(Sub, Claims("[1]"), default)).Should().Be(ClaimWriteResult.Written);
    }

    [Fact]
    public async Task UserDeleter_DeletesTheUser_AndCountsAMissingOneAsDeleted()
    {
        var gone = false;
        var (writer, http) = Create(request => request.Method == HttpMethod.Delete
            ? new HttpResponseMessage(gone ? HttpStatusCode.NotFound : HttpStatusCode.NoContent)
            : Default(request));
        var admin = (KeycloakAdminClient)typeof(KeycloakClaimWriter)
            .GetField("_admin", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(writer)!;
        var deleter = new KeycloakUserDeleter(admin);

        (await deleter.DeleteAsync(Sub, default)).Should().Be(Accounts.Application.Accounts.IdentityDeleteResult.Deleted);
        http.Requests.Last().Method.Should().Be(HttpMethod.Delete);
        http.Requests.Last().RequestUri!.ToString().Should().Be(UserUrl);
        http.Requests.Last().Headers.Authorization!.Parameter.Should().Be("admin-token");

        gone = true;
        (await deleter.DeleteAsync(Sub, default)).Should().Be(Accounts.Application.Accounts.IdentityDeleteResult.NotFound);
    }

    [Fact]
    public async Task UserDeleter_ThrowsOnErrors_SoTheDeletionIsRetried()
    {
        var (writer, _) = Create(request => request.Method == HttpMethod.Delete
            ? Json(HttpStatusCode.Forbidden, """{"error":"unknown_error"}""")
            : Default(request));
        var admin = (KeycloakAdminClient)typeof(KeycloakClaimWriter)
            .GetField("_admin", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(writer)!;

        var error = await new KeycloakUserDeleter(admin).Invoking(d => d.DeleteAsync(Sub, default))
            .Should().ThrowAsync<HttpRequestException>();
        error.Which.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
