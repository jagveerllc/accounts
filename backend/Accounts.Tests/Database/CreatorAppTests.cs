using System.Net;
using System.Text.Json;
using Accounts.Application.Catalog;
using Accounts.Tests.TestSupport;
using Jagveer.Platform.Contracts.Accounts;

namespace Accounts.Tests.Database;

public partial class PostgresMarketplaceTests
{
    /// <summary>
    /// Nothing in Accounts knows this app or what is sold in it, only its descriptor and the installation's settings do. The apps
    /// call Accounts as the examples in the shared packages say.
    /// </summary>
    [PostgresFact]
    public async Task Any_app_can_have_a_creator_marketplace()
    {
        const string app = "chaox";
        var settings = CreatorTest.Settings(alone: true);
        settings["Marketplace:CreatorProducts:0"] = app;
        settings[$"Marketplace:DeliveryChecks:{app}:Url"] = "https://delivery.example.test/check";
        settings[$"Marketplace:DeliveryChecks:{app}:Secret"] = new string('k', 32);
        settings[$"App:ProductLinks:{app}:AppUrl"] = "https://app.lab.test/";
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = settings, Open = true, Policy = o => o.Offers.Clear() };
        await using var setup = stub.Start(db, catalog => catalog.ProductDescriptors = new Dictionary<string, ProductDescriptor>(catalog.Descriptors)
        {
            [app] = catalog.Descriptors[app] with
            {
                Marketplace = new() { SellAt = "/library", Items = [new("model", "Simulation", "/s/{id}", "txcd_10202000"), new("data-set", "Data set")] }
            }
        });
        using var client = setup.Factory.ClientFor(TestTokens.Service(app + "-service"));
        var seller = new TestUser(setup.Factory, "Applicant");
        await CreatorTest.Enroll(setup, seller);
        var buyer = new TestUser(setup.Factory, "Reader");
        await buyer.MeAsync();
        var (id, workspace) = (Guid.NewGuid(), await seller.PersonalIdAsync());
        var resource = $"simulation-{id:N}";
        Task<JsonElement> Play(string name) => client.ExchangeAsync(name,
        [
            ("lab-east", app), ("sample-6f650196fd384410bbde0a277a426dc6", resource), ("example-owner", seller.Sub), ("example-user", buyer.Sub),
            ("ws_lab", workspace)
        ]);

        var config = (await setup.Factory.CreateClient().GetJsonAsync("/api/config")).GetProperty("settings").GetProperty("products")
            .EnumerateArray().Single(product => product.Str("key") == app).GetProperty("marketplace");
        Assert.Equal("""{"sellAt":"/library","items":[{"type":"model","name":"Simulation","page":"/s/{id}"},{"type":"data-set","name":"Data set","page":null}]}""",
            config.GetRawText());

        Assert.Equal("new", (await Play("listing")).Str("state"));
        var work = new CommerceListingRequest(resource, "sale", seller.Sub, workspace, "v7")
        {
            Product = app, Action = "offer", Label = "Tide model", ArtifactType = "poem", Amount = 2000, PolicyRevision = 1
        };
        await client.PostJsonAsync(Listings, work, HttpStatusCode.BadRequest); // Another app's type.
        Assert.Equal("pending", (await Play("offer")).Str("state"));
        await client.PostJsonAsync(Listings, work with { ArtifactType = "data-set", Revision = 1 }, HttpStatusCode.BadRequest);
        var console = new ProviderRequests(setup.Factory);
        await console.ManifestAsync("sub-operator");
        var row = (await console.ListAsync("sub-operator", "creators", resource)).Items.Single();
        Assert.Equal(("Simulation", $"https://app.lab.test/s/{id:D}"), (row.Values["kind"], row.Values["page"]));
        await CreatorTest.Review(setup, "accept", resource);
        await client.PostJsonAsync(Listings, work with { ArtifactType = "model", Action = "price", Revision = 1 }, HttpStatusCode.OK);

        var offer = (await Play("quote")).GetProperty("offers")[0];
        await buyer.Client.PostJsonAsync(Market + "/checkout", new
        {
            offer = offer.Str("id"), revision = 2, attempt = stub.Order, termsVersion = offer.Str("termsVersion"), adult = true, country = "US"
        }, HttpStatusCode.OK);
        var checkout = stub.Calls.Single(c => c is { Path: "/v1/checkout/sessions", Body.Length: > 0 });
        Assert.Equal("txcd_10202000", checkout.Field("line_items[0][price_data][product_data][tax_code]"));
        Assert.EndsWith($"/marketplace?product={app}&resource={resource}&artifact=model", checkout.Field("cancel_url"));
        stub.Open = false;
        await Pay(setup, stub);

        Assert.Equal(resource, (await Play("purchases")).GetProperty("resources")[0].GetString());
        Assert.Equal(1, (await Play("sales")).GetProperty("sales")[0].GetProperty("allTime").GetProperty("count").GetInt32());
        await Play("withdraw");
        var paused = await client.PostJsonAsync(Listings + "/status", work, HttpStatusCode.OK);
        Assert.Equal("paused", paused.Str("state"));

        // The app stopped selling this type: nothing new, but its owner can still end the sale.
        await db.ScalarAsync("""
            WITH resources AS (UPDATE market_resources SET artifact_type='retired')
            UPDATE market_listings SET artifact_type='retired',state='active'
            """);
        var old = work with { ArtifactType = "retired", Revision = paused.GetProperty("revision").GetInt32() };
        await client.PostJsonAsync(Listings, old with { Action = "price" }, HttpStatusCode.BadRequest);
        Assert.Equal("paused", (await client.PostJsonAsync(Listings, old with { Action = "pause" }, HttpStatusCode.OK)).Str("state"));
    }

    [PostgresFact]
    public async Task An_app_that_does_not_say_what_people_sell_gets_no_creator_marketplace()
    {
        var settings = CreatorTest.Settings();
        settings["Marketplace:CreatorProducts:0"] = "chaox";
        settings["Marketplace:DeliveryChecks:chaox:Url"] = "https://delivery.example.test/check";
        settings["Marketplace:DeliveryChecks:chaox:Secret"] = new string('k', 32);
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = settings };
        await using var setup = stub.Start(db);
        var refused = Assert.ThrowsAny<Exception>(() => setup.Factory.CreateClient());
        Assert.Contains("Marketplace:CreatorProducts has chaox", refused.ToString());
    }
}
