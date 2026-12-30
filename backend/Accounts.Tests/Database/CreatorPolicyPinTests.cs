using System.Net;
using Accounts.Application.Commerce;
using Accounts.Tests.TestSupport;
using Jagveer.Platform.Contracts.Accounts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Accounts.Tests.Database;

public partial class PostgresMarketplaceTests
{
    [Fact]
    public void Only_the_published_agreement_and_six_terms_match_an_optional_pin()
    {
        var pin = new CreatorPolicyPin("seller-v1", 1000, 99, 19999, 2500, 14, 14);
        var options = new MarketplaceOptions { CreatorTerms = "seller-v1" };
        var policy = new CreatorPolicy(1000, 99, 19999, 2500, 14, 14, 1);
        Assert.True(options.MatchesAgreement(policy with { BasisPoints = 1500 }));
        options.ExpectedCreatorPolicy = pin;
        Assert.True(options.MatchesAgreement(policy with { Revision = 2 }));
        Assert.False(options.MatchesAgreement(policy with { BasisPoints = 0 }));
        Assert.False(options.MatchesAgreement(policy with { MinimumCents = 100 }));
        Assert.False(options.MatchesAgreement(policy with { MaximumCents = 20000 }));
        Assert.False(options.MatchesAgreement(policy with { PayoutCents = 500 }));
        Assert.False(options.MatchesAgreement(policy with { HoldDays = 15 }));
        Assert.False(options.MatchesAgreement(policy with { RefundDays = 1 }));
        options.CreatorTerms = "seller-v2";
        Assert.False(options.MatchesAgreement(policy));
    }

    [PostgresFact]
    public async Task Reaccepted_new_agreement_expires_an_old_unpaid_session_even_if_prices_are_unchanged()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var seller = new TestUser(setup.Factory, "Applicant");
        await CreatorTest.Enroll(setup, seller);
        var work = await PublishWork(setup, client, Work(await seller.PersonalIdAsync(), seller.Sub));
        var buyer = new TestUser(setup.Factory, "Reader");
        await buyer.MeAsync();
        var checkout = await SelectCreatorOffer(client, work, buyer, stub.Order);
        await buyer.Client.PostJsonAsync(Market + "/checkout", checkout, HttpStatusCode.OK);
        var options = setup.Factory.Services.GetRequiredService<IOptions<MarketplaceOptions>>().Value;
        options.CreatorTerms = "seller-v2";
        await seller.Client.PostJsonAsync(Market + "/apply", new SellerApplication(options.CreatorTerms, true,
            "US", true, true, "I create original games.", 2, options.CreatorTermsUrl, 1), HttpStatusCode.OK);
        await CreatorTest.Review(setup, "admit", await seller.AccountIdAsync());
        await InspectCreatorOrders(setup);
        Assert.True(await Process(setup));
        Assert.True(stub.Expired);
    }

    [PostgresFact]
    public async Task Published_policy_guards_new_and_resumed_checkout_without_changing_an_existing_sale()
    {
        var settings = CreatorTest.Settings();
        const string pin = "Marketplace:ExpectedCreatorPolicy:";
        settings[pin + "Terms"] = "seller-v1";
        settings[pin + "BasisPoints"] = "1000";
        settings[pin + "MinimumCents"] = "99";
        settings[pin + "MaximumCents"] = "19999";
        settings[pin + "PayoutCents"] = "2500";
        settings[pin + "HoldDays"] = settings[pin + "RefundDays"] = "14";
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = settings, Open = true };
        await using var setup = stub.Start(db);
        using var service = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var creator = new TestUser(setup.Factory, "Applicant");
        Assert.NotNull(setup.Factory.Services.GetRequiredService<IOptions<MarketplaceOptions>>().Value.ExpectedCreatorPolicy);
        await CreatorTest.Enroll(setup, creator);
        var work = Work(await creator.PersonalIdAsync(), creator.Sub);
        await PublishWork(setup, service, work);
        var buyer = new TestUser(setup.Factory, "Reader");
        await buyer.MeAsync();
        var request = new CommerceQuoteRequest(work.Product, work.Resource, work.Version, buyer.Sub);
        var price = (await service.PostJsonAsync(Quote, request, HttpStatusCode.OK)).GetProperty("offers").EnumerateArray().Single();
        var purchase = new
        {
            offer = price.Str("id"), revision = price.GetProperty("revision").GetInt32(),
            termsVersion = price.Str("termsVersion"), adult = true, country = "US", attempt = stub.Order
        };

        // Simulate an out-of-band edit without a revision bump.
        foreach (var column in new[] { "basis_points", "minimum_cents", "maximum_cents", "payout_cents", "hold_days", "refund_days" })
        {
            var delta = column == "refund_days" ? -1 : 1;
            await db.ScalarAsync($"UPDATE market_creator_policy SET {column}={column}+({delta})");
            Assert.Empty((await service.PostJsonAsync(Quote, request, HttpStatusCode.OK)).GetProperty("offers").EnumerateArray());
            await buyer.Client.PostJsonAsync(Market + "/checkout", purchase, HttpStatusCode.Conflict);
            await db.ScalarAsync($"UPDATE market_creator_policy SET {column}={column}-({delta})");
        }
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_orders"));
        await buyer.Client.PostJsonAsync(Market + "/checkout", purchase, HttpStatusCode.OK);
        await db.ScalarAsync("UPDATE market_creator_policy SET refund_days=0");
        await buyer.Client.PostJsonAsync(Market + "/checkout", purchase, HttpStatusCode.Conflict);
        Assert.Single(stub.Calls, c => c.Path == "/v1/checkout/sessions");

        // A capture that won the race still belongs to the buyer under the original terms.
        stub.Open = false;
        await Pay(setup, stub);
        var receipt = (await buyer.Client.GetJsonAsync(Market + "/purchases")).EnumerateArray().Single();
        Assert.Equal(14, receipt.GetProperty("refund_days").GetInt32());
        Assert.True((await service.PostJsonAsync(Access, request, HttpStatusCode.OK)).GetProperty("granted").GetBoolean());
    }
}
