using System.Net;
using Accounts.Tests.TestSupport;
using Xunit;

namespace Accounts.Tests.Database;

public partial class PostgresMarketplaceTests
{
    [PostgresFact]
    public async Task CreatorListing_policy_change_promptly_expires_only_a_confirmed_unpaid_session()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var seller = new TestUser(setup.Factory,"Applicant");
        await CreatorTest.Enroll(setup,seller);
        var work = await PublishWork(setup,client,Work(await seller.PersonalIdAsync(),seller.Sub));
        var buyer = new TestUser(setup.Factory,"Reader");
        await buyer.MeAsync();
        var checkout = await SelectCreatorOffer(client,work,buyer,stub.Order);
        await buyer.Client.PostJsonAsync(Market+"/checkout",checkout,HttpStatusCode.OK);
        await InspectCreatorOrders(setup);
        Assert.True(await Process(setup));
        Assert.False(stub.Expired);
        await CreatorTest.Review(setup,"terms","policy","commission=3000");
        await InspectCreatorOrders(setup);
        Assert.True(await Process(setup));
        Assert.True(stub.Expired);
        Assert.Single(stub.Calls,c => c.Path.EndsWith("/expire",StringComparison.Ordinal));
        Assert.Equal(1,await db.ScalarAsync("SELECT count(*) FROM market_orders WHERE closed"));
        await seller.Client.PostJsonAsync(Market+"/apply",CreatorTest.Application(2,2),HttpStatusCode.OK);
        await CreatorTest.Review(setup,"admit",await seller.AccountIdAsync());
        stub.NewSessionId = "cs_replacement";
        var next = await SelectCreatorOffer(client,work,buyer,Guid.NewGuid());
        await buyer.Client.PostJsonAsync(Market+"/checkout",next,HttpStatusCode.OK);
        Assert.Equal(1,await db.ScalarAsync("""
            SELECT count(*) FROM market_orders WHERE NOT closed AND session_id='cs_replacement'
              AND terms->'creator'->'policy'->>'basisPoints'='3000'
            """));
    }

    [PostgresFact]
    public async Task CreatorListing_conflicting_expiry_signal_cannot_release_an_order_for_repurchase()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var seller = new TestUser(setup.Factory,"Applicant");
        await CreatorTest.Enroll(setup,seller);
        var work = await PublishWork(setup,client,Work(await seller.PersonalIdAsync(),seller.Sub));
        var buyer = new TestUser(setup.Factory,"Reader");
        await buyer.MeAsync();
        var checkout = await SelectCreatorOffer(client,work,buyer,stub.Order);
        await buyer.Client.PostJsonAsync(Market+"/checkout",checkout,HttpStatusCode.OK);
        await CreatorTest.Review(setup,"terms","policy","commission=3000");
        stub.PaidAtExpiry = true;
        await InspectCreatorOrders(setup);
        await Assert.ThrowsAsync<InvalidDataException>(() => Process(setup));
        Assert.Equal(1,await db.ScalarAsync("SELECT count(*) FROM market_orders WHERE NOT closed"));
        Assert.Single(stub.Calls,c => c.Path=="/v1/checkout/sessions");
    }
}
