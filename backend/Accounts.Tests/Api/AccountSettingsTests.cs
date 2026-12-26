using System.Net;
using System.Text.Json;
using Accounts.Domain.Accounts;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

/// <summary>What a person decided for themselves (saas-design.md 12.20): shared by every app, or one app's own.</summary>
public sealed class AccountSettingsTests
{
    private static HttpClient App(AccountsApiFactory factory, string product) =>
        factory.ClientFor(TestTokens.Service(product + "-service"));

    private static async Task<string> ReadAsync(HttpClient app, string product, string sub) =>
        (await app.GetJsonAsync($"/v1/accounts/{sub}/settings?product={product}")).GetProperty("settings").GetRawText();

    private static Task<JsonElement> SetAsync(HttpClient app, string product, string sub, string key, object value,
        HttpStatusCode expected = HttpStatusCode.NoContent) =>
        app.PutJsonAsync($"/v1/accounts/{sub}/settings/{key}", new { product, value }, expected);

    [Fact]
    public async Task A_shared_setting_is_the_same_in_every_app_and_the_others_stay_with_their_app()
    {
        await using var factory = new AccountsApiFactory();
        var (ada, bob) = (new TestUser(factory, "Ada"), new TestUser(factory, "Bob"));
        await ada.MeAsync();
        await bob.MeAsync();
        var (caxadia, chaox) = (App(factory, "caxadia"), App(factory, "chaox"));

        await SetAsync(caxadia, "caxadia", ada.Sub, "theme", "light");
        await SetAsync(caxadia, "caxadia", ada.Sub, "feed.hidden", new[] { "poem", "game" });
        await SetAsync(chaox, "chaox", ada.Sub, "feed.hidden", true);
        await SetAsync(chaox, "chaox", ada.Sub, "theme", "dark");
        await ada.Client.PutJsonAsync("/api/settings/singleKeys", new { value = false }, HttpStatusCode.NoContent);

        (await ReadAsync(caxadia, "caxadia", ada.Sub)).Should().Be("""{"feed.hidden":["poem","game"],"singleKeys":false,"theme":"dark"}""");
        (await ReadAsync(chaox, "chaox", ada.Sub)).Should().Be("""{"feed.hidden":true,"singleKeys":false,"theme":"dark"}""");
        (await ada.Client.GetJsonAsync("/api/settings")).GetRawText().Should().Be("""{"singleKeys":false,"theme":"dark"}""");
        (await ReadAsync(caxadia, "caxadia", bob.Sub)).Should().Be("{}");
    }

    [Fact]
    public async Task What_can_not_be_kept_is_refused()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada");
        await ada.MeAsync();
        var app = App(factory, "caxadia");

        await SetAsync(app, "caxadia", ada.Sub, "theme", "pink", HttpStatusCode.BadRequest);
        await SetAsync(app, "caxadia", ada.Sub, "Not%20a%20name", 1, HttpStatusCode.BadRequest);
        await SetAsync(app, "caxadia", ada.Sub, "long", new string('x', 1999), HttpStatusCode.BadRequest);
        await SetAsync(app, "caxadia", ada.Sub, "long", new string('x', 1998));
        await app.PutJsonAsync($"/v1/accounts/{ada.Sub}/settings/feed.hidden", new { product = "caxadia" }, HttpStatusCode.BadRequest);
        (await ada.Client.PutJsonAsync("/api/settings/feed.hidden", new { value = true }, HttpStatusCode.BadRequest))
            .Code().Should().Be("validation");

        (await SetAsync(app, "chaox", ada.Sub, "theme", "dark", HttpStatusCode.Forbidden)).Code().Should().Be("product-mismatch");
        (await SetAsync(app, "caxadia", "sub-nobody", "theme", "dark", HttpStatusCode.NotFound)).Code().Should().Be("account-not-found");
        (await ReadAsync(app, "caxadia", "sub-nobody")).Should().Be("{}", "their app shows its defaults");
        (await factory.CreateClient().GetAsync("/api/settings")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await ada.Client.GetAsync($"/v1/accounts/{ada.Sub}/settings?product=caxadia")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task An_app_keeps_a_limited_number_and_can_still_change_them()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada");
        await ada.MeAsync();
        var app = App(factory, "caxadia");
        for (var i = 0; i < AccountSetting.MaxPerProduct; i++)
            await SetAsync(app, "caxadia", ada.Sub, "s" + i, i);

        (await SetAsync(app, "caxadia", ada.Sub, "more", 1, HttpStatusCode.Conflict)).Code().Should().Be("too-many-settings");
        await SetAsync(app, "caxadia", ada.Sub, "s7", "changed");
        await SetAsync(app, "caxadia", ada.Sub, "theme", "dark");
        await SetAsync(App(factory, "chaox"), "chaox", ada.Sub, "more", 1);
    }

    [Fact]
    public Task They_are_exported_and_deleted_with_the_account() => ExportedAndDeletedAsync(null);

    /// <summary>With the row lock that keeps a late change from staying behind a deletion.</summary>
    [PostgresFact]
    public async Task They_are_exported_and_deleted_on_PostgreSQL()
    {
        await using var database = TemporaryDatabase.Create();
        await ExportedAndDeletedAsync(database.ConnectionString);
    }

    private static async Task ExportedAndDeletedAsync(string? postgres)
    {
        await using var factory = new AccountsApiFactory(postgresConnectionString: postgres);
        var (ada, bob) = (new TestUser(factory, "Ada"), new TestUser(factory, "Bob"));
        await ada.MeAsync();
        await bob.MeAsync();
        var app = App(factory, "caxadia");
        if (postgres is not null) // SQLite here has one connection, which takes one transaction at a time.
            await Task.WhenAll(Enumerable.Range(0, 4).Select(i => SetAsync(app, "caxadia", ada.Sub, "feed.hidden", new[] { "poem", "é" + i })));
        await SetAsync(app, "caxadia", ada.Sub, "feed.hidden", new[] { "poem" });
        await SetAsync(app, "caxadia", ada.Sub, "language", "pt-BR");
        await SetAsync(app, "caxadia", bob.Sub, "language", "de");

        var exported = (await ada.Client.GetJsonAsync("/api/account/export")).GetProperty("settings").EnumerateArray().ToList();
        exported.Select(s => (s.GetProperty("app").GetString(), s.Str("name"), s.GetProperty("value").ValueKind)).Should().Equal(
            (null, "language", JsonValueKind.String), ("caxadia", "feed.hidden", JsonValueKind.Array));

        await ada.Client.PostJsonAsync("/api/account/delete", new { confirmation = ada.Email }, HttpStatusCode.NoContent);

        await SetAsync(app, "caxadia", ada.Sub, "language", "fr", HttpStatusCode.NotFound);
        (await factory.WithScopeAsync(services =>
            services.GetRequiredService<AccountsDbContext>().AccountSettings.Select(s => s.Value).ToListAsync())).Should().Equal("\"de\"");
    }
}
