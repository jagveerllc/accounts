using System.Net;
using Accounts.Api.Endpoints;
using Accounts.Tests.TestSupport;
using FluentAssertions;

namespace Accounts.Tests.Api;

public class AuthAndConfigTests
{
    [Fact]
    public async Task Config_IsAnonymous_AndHasNoSecrets()
    {
        await using var factory = new AccountsApiFactory();

        var config = await factory.CreateClient().GetJsonAsync("/api/config");

        config.GetProperty("signIn").Str("clientId").Should().Be("account-center");
        config.GetProperty("signIn").Str("authority").Should().Be(TestTokens.Issuer);
        config.GetProperty("account").Str("account").Should().Be(AccountsApiFactory.PublicUrl);
        var settings = config.GetProperty("settings");
        settings.GetProperty("linkedAccounts").GetBoolean().Should().BeFalse();
        settings.GetProperty("products").EnumerateArray().Select(p => p.Str("key")).Should().Equal("arxtic", "ayrport", "biostox", "caxadia", "chaox", "xygnal");
        settings.GetProperty("returnUrlOrigins").EnumerateArray().Select(o => o.GetString()).Should().Equal("https://app.chaox.test");
        settings.GetProperty("devCredit").GetBoolean().Should().BeTrue();
        config.GetRawText().Should().NotContainAny("secret", "Secret");
        settings.GetProperty("products").EnumerateArray().Should().AllSatisfy(p =>
        {
            p.GetProperty("appUrl").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
            p.GetProperty("siteUrl").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        });
    }

    [Fact]
    public async Task Config_HasTheInstallationsNameAndLinks_AndNoMarketplace()
    {
        await using var factory = new AccountsApiFactory(new Dictionary<string, string?>
        {
            ["Instance:Name"] = "Northwind Accounts",
            ["Instance:ApprovedSubjects:0"] = "sub-private",
            ["Links:Source"] = "https://example.org/source"
        });
        var config = await factory.CreateClient().GetJsonAsync("/api/config");
        config.GetProperty("app").Str("name").Should().Be("Northwind Accounts");
        config.GetProperty("settings").GetProperty("marketplace").GetBoolean().Should().BeFalse();
        config.GetProperty("customization").GetProperty("links").Str("source").Should().Be("https://example.org/source");
        config.GetRawText().Should().NotContain("sub-private");
    }

    [Fact]
    public async Task Config_LinksToTheSourceOfTheRunningVersion()
    {
        await using var factory = new AccountsApiFactory();
        var config = await factory.CreateClient().GetJsonAsync("/api/config");
        config.GetProperty("customization").GetProperty("links").Str("source").Should()
            .Be("https://github.com/jagveerllc/accounts/tree/" + ConfigEndpoints.GitRef(config.GetProperty("app").Str("version")!));
    }

    [Theory]
    [InlineData("0.31.2", "v0.31.2")]
    [InlineData("0.0.0-main.sha-071e1df", "071e1df")]
    [InlineData("0.0.0-dev", "main")]
    public void ALinksRef_IsTheTagOrTheCommit(string version, string expected) =>
        ConfigEndpoints.GitRef(version).Should().Be(expected);

    [Fact]
    public async Task Config_AdvertisesLinkedAccounts_WhenTheRealmSupportsThem()
    {
        await using var factory = new AccountsApiFactory(new Dictionary<string, string?>
        {
            ["Accounts:LinkedAccounts"] = "true"
        });

        var config = await factory.CreateClient().GetJsonAsync("/api/config");
        config.GetProperty("settings").GetProperty("linkedAccounts").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Config_HasTheEnvironmentsLinks_ForCatalogProductsOnly()
    {
        await using var factory = new AccountsApiFactory(new Dictionary<string, string?>
        {
            ["App:ProductLinks:chaox:AppUrl"] = " https://app.staging.chaox.test ",
            ["App:ProductLinks:chaox:SiteUrl"] = "https://staging.chaox.test",
            ["App:ProductLinks:Arxtic:AppUrl"] = "https://app.staging.arxtic.test",
            ["App:ProductLinks:biostox:SiteUrl"] = "",
            ["App:ProductLinks:nosuchproduct:AppUrl"] = "https://app.nosuchproduct.test",
        });

        var config = await factory.CreateClient().GetJsonAsync("/api/config");

        var products = config.GetProperty("settings").GetProperty("products").EnumerateArray().ToDictionary(p => p.Str("key")!);
        products.Keys.Should().Equal("arxtic", "ayrport", "biostox", "caxadia", "chaox", "xygnal");
        products["chaox"].Str("appUrl").Should().Be("https://app.staging.chaox.test");
        products["chaox"].Str("siteUrl").Should().Be("https://staging.chaox.test");
        products["arxtic"].Str("appUrl").Should().Be("https://app.staging.arxtic.test", "product keys match case-insensitively");
        products["arxtic"].GetProperty("siteUrl").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        products["biostox"].GetProperty("siteUrl").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null, "empty is no link");
        config.GetRawText().Should().NotContain("nosuchproduct", "only catalog products are listed");
    }

    [Fact]
    public async Task AccountCenterApi_NeedsAnAccountCenterToken()
    {
        await using var factory = new AccountsApiFactory();

        (await factory.CreateClient().GetAsync("/api/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await factory.ClientFor(TestTokens.User("sub-x", "x@example.com", audience: "chaox")).GetAsync("/api/me"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized, "a product's token is not for the account center");
        (await factory.ClientFor(TestTokens.Service("chaox-service")).GetAsync("/api/me"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized, "service tokens can't use the account center");
        (await factory.ClientFor("not-a-jwt").GetAsync("/api/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AccountCenterApi_AcceptsOnlyTheAccountCentersAccessTokens()
    {
        await using var factory = new AccountsApiFactory();

        (await factory.ClientFor(TestTokens.User("sub-x", "x@example.com")).GetAsync("/api/me"))
            .StatusCode.Should().Be(HttpStatusCode.OK, "an access token issued to the account center");
        (await factory.ClientFor(TestTokens.User("sub-x", "x@example.com", type: "ID")).GetAsync("/api/me"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized, "an ID token has the same aud and azp, but isn't an access token");
        (await factory.ClientFor(TestTokens.User("sub-x", "x@example.com", type: "Refresh")).GetAsync("/api/me"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized, "a refresh token isn't an access token");
        (await factory.ClientFor(TestTokens.User("sub-x", "x@example.com", type: null)).GetAsync("/api/me"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized, "a token without typ isn't one of Keycloak's access tokens");
        (await factory.ClientFor(TestTokens.User("sub-x", "x@example.com", type: "bearer")).GetAsync("/api/me"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized, "typ is compared exactly");
        (await factory.ClientFor(TestTokens.User("sub-x", "x@example.com", authorizedParty: "accounts-dev-cli")).GetAsync("/api/me"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized, "another client's token, even with the account center's aud");
        (await factory.ClientFor(TestTokens.User("sub-x", "x@example.com", authorizedParty: "arxtic")).GetAsync("/api/me"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized, "a product's token with the account center's aud");
    }

    [Fact]
    public async Task ServiceApis_AcceptOnlyAccessTokens()
    {
        await using var factory = new AccountsApiFactory();

        (await factory.ClientFor(TestTokens.Service("arxtic-service")).GetAsync("/v1/account-deletions"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await factory.ClientFor(TestTokens.Service("arxtic-service", type: "ID")).GetAsync("/v1/account-deletions"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await factory.ClientFor(TestTokens.Service("arxtic-service", type: null)).GetAsync("/v1/account-deletions"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await factory.ClientFor(TestTokens.Service("arxtic-service", expires: DateTime.UtcNow.AddMinutes(-1))).GetAsync("/v1/account-deletions"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized, "only clocks half a minute apart are allowed for");
    }

    [Fact]
    public async Task UsageApi_NeedsAnAppsServiceToken()
    {
        await using var factory = new AccountsApiFactory();
        var body = new { workspaceId = "ws_01jbx0000000000000000000000", product = "chaox", accountSub = "x", meter = "chaox.ai_tokens", quantity = 1, idempotencyKey = "k" };

        (await factory.CreateClient().PostJsonAsync("/v1/usage/reservations", body, HttpStatusCode.Unauthorized)).ValueKind
            .Should().NotBe(System.Text.Json.JsonValueKind.Undefined);
        await factory.ClientFor(TestTokens.User("sub-x", "x@example.com"))
            .PostJsonAsync("/v1/usage/reservations", body, HttpStatusCode.Unauthorized);
        await factory.ClientFor(TestTokens.Service("chaox-service", audience: "chaox"))
            .PostJsonAsync("/v1/usage/reservations", body, HttpStatusCode.Unauthorized);
        (await factory.ClientFor(TestTokens.Service("other-service"))
            .PostJsonAsync("/v1/usage/reservations", body, HttpStatusCode.Forbidden)).Code().Should().Be("unknown-client");
    }

    [Fact]
    public async Task Health_IsAnonymous()
    {
        await using var factory = new AccountsApiFactory();

        (await factory.CreateClient().GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await factory.CreateClient().GetStringAsync("/health/ready")).Should().Be("Healthy");
    }

    [Fact]
    public async Task Errors_AreProblemDetails()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada");

        var response = await ada.Client.GetAsync("/api/workspaces/no-such-team");
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var problem = await ApiExtensions.ReadAsync(response, HttpStatusCode.NotFound);

        problem.Code().Should().Be("workspace-not-found");
        problem.Str("type").Should().Be("workspace-not-found");
        problem.GetProperty("status").GetInt32().Should().Be(404);

        var invalid = await ada.Client.PostJsonAsync("/api/workspaces", new { name = "" }, HttpStatusCode.BadRequest);
        invalid.Code().Should().Be("validation");
        invalid.GetProperty("errors").TryGetProperty("name", out _).Should().BeTrue();
    }

    [Fact]
    public async Task Lookups_HaveTheirOwnAnonymousLimitAndDoNotBlockSignedInAccounts()
    {
        await using var factory = new AccountsApiFactory();
        using var browser = factory.CreateClient();
        async Task<HttpStatusCode> Unsubscribe()
        {
            using var response = await browser.PostAsync("/api/email/unsubscribe?token=unknown", null);
            return response.StatusCode;
        }
        for (var i = 0; i < 300; i++)
            (await Unsubscribe()).Should().NotBe(HttpStatusCode.TooManyRequests);
        (await Unsubscribe()).Should().Be(HttpStatusCode.TooManyRequests);
        var user = new TestUser(factory, "Ada");
        (await user.Client.GetAsync("/api/handles/ada")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await browser.GetAsync("/api/config")).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
