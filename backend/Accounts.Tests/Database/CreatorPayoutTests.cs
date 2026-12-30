using System.Net;
using Accounts.Application.Commerce;
using Accounts.Infrastructure.Commerce;
using Accounts.Tests.TestSupport;
using Jagveer.Platform.Contracts.Accounts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Accounts.Tests.Database;

public partial class PostgresMarketplaceTests
{
    [PostgresFact]
    public async Task CreatorListing_simultaneous_previews_share_inflight_checks_and_only_shown_offers_use_a_recent_answer()
    {
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings() };
        await using var db = TemporaryDatabase.Create();
        await using var setup = stub.Start(db);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stub.BeforeResponse = call =>
        {
            if (call.Path != "/v2/core/accounts/acct_creator") return Task.CompletedTask;
            started.TrySetResult();
            return release.Task;
        };
        await setup.Factory.WithScopeAsync(async services =>
        {
            var checks = services.GetRequiredService<CreatorPayoutChecks>();
            var policy = services.GetRequiredService<IOptions<MarketplaceOptions>>().Value;
            using var cancelled = new CancellationTokenSource();
            var first = checks.ReadAsync(["acct_creator"],policy,1,cancelled.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var others = Enumerable.Range(0,20)
                .Select(_ => checks.ReadAsync(["acct_creator"],policy,1,CancellationToken.None)).ToArray();
            cancelled.Cancel();
            try { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first); }
            finally { release.TrySetResult(); }
            Assert.All(await Task.WhenAll(others),answer => Assert.True(answer["acct_creator"]));
            Assert.Single(stub.Calls,c => c.Path == "/v1/account");
            Assert.Single(stub.Calls,c => c.Path == "/v2/core/accounts/acct_creator");
            stub.EnabledForPayouts = false;
            Assert.True((await checks.ReadAsync(["acct_creator"],policy,1,CancellationToken.None,recent: true))["acct_creator"]);
            Assert.False((await checks.ReadAsync(["acct_creator"],policy,1,CancellationToken.None))["acct_creator"]);
            var store = services.GetRequiredService<MarketStore>();
            Assert.Equal("suspended",await store.CreatorPayoutStatusAsync(
                new MarketStore.Enrolled("owner","acct_creator","US",true),false,CancellationToken.None));
        });
    }

    [PostgresFact]
    public async Task CreatorListing_pending_before_enrollment_stays_visible_and_can_resume_review()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings() };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var seller = new TestUser(setup.Factory, "Applicant");
        var work = Work(await seller.PersonalIdAsync(),seller.Sub);
        await seller.Client.PostJsonAsync(Market+"/apply",CreatorTest.Application(),HttpStatusCode.OK);
        await CreatorTest.Review(setup,"admit",await seller.AccountIdAsync());
        var submitted = await client.PostJsonAsync(Listings,work,HttpStatusCode.OK);
        Assert.Equal("pending",submitted.Str("state"));
        Assert.Equal("not-started",(await seller.Client.GetJsonAsync(Market)).Str("payoutStatus"));
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        var pending = Assert.Single((await service.ListAsync("sub-operator","creators",work.Resource)).Items);
        Assert.Equal("Waiting for the seller to set up their payouts",pending.Values["state"]);
        async Task<string[]> Kinds(string view) => (await service.ListAsync("sub-operator","creators",view: view)).Items
            .Select(i => i.Values["kind"]).ToArray();
        Assert.Equal(["Seller"],await Kinds("sellers"));
        Assert.Equal(["Story"],await Kinds("listings"));
        Assert.Empty(await Kinds("review"));
        Assert.Equal(["Terms"],await Kinds("policy"));
        Assert.Contains("Audit",await Kinds("history"));
        // Who asks and where the title is, so that the reviewer can look at it.
        var handle = (await seller.Client.GetJsonAsync("/api/workspaces")).EnumerateArray().First().Str("slug");
        Assert.Equal((work.Label,"@"+handle,"$20.00"),(pending.Values["target"],pending.Values["seller"],pending.Values["price"]));
        Assert.Equal($"https://app.ayrport.test/artifacts/{Guid.ParseExact(work.Resource[6..],"N"):D}",pending.Values["page"]);
        Assert.Equal("return",Assert.Single(pending.Actions));
        await seller.Client.PostJsonAsync(Market+"/enroll",new { country="US" },HttpStatusCode.OK);
        stub.EnabledForPayouts = false;
        var resumed = Assert.Single((await service.ListAsync("sub-operator","creators",work.Resource)).Items);
        Assert.Equal(pending.Id,resumed.Id);
        Assert.Contains("accept",resumed.Actions);
        Assert.Equal(["Story"],await Kinds("review"));
        // Stripe still wants something from the seller. It is said, and doesn't stand in the way.
        const string open = "Payouts not finished at Stripe. Nobody can buy it yet.";
        Assert.Equal("To review. "+open,resumed.Values["state"]);
        await CreatorTest.Review(setup,"accept",work.Resource);
        Assert.Equal("active",(await client.PostJsonAsync(Listings+"/status",work,HttpStatusCode.OK)).Str("state"));
    }

    [PostgresFact]
    public async Task CreatorListing_unavailable_payouts_hide_quotes_and_do_not_authorize_payments()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var seller = new TestUser(setup.Factory,"Applicant");
        await CreatorTest.Enroll(setup,seller);
        var work = Work(await seller.PersonalIdAsync(),seller.Sub);
        var sale = await PublishWork(setup,client,work);
        await PublishWork(setup,client,work with { Kind = "tip" });
        var buyer = new TestUser(setup.Factory,"Reader");
        await buyer.MeAsync();
        var request = new CommerceQuoteRequest(sale.Product,sale.Resource,sale.Version,buyer.Sub);
        stub.EnabledForPayouts = false;
        Assert.Equal("needs-attention",(await seller.Client.GetJsonAsync(Market)).Str("payoutStatus"));
        foreach (var title in new[] { request, request with { AccountSub=null } })
            Assert.Empty((await client.PostJsonAsync(Quote,title,HttpStatusCode.OK)).GetProperty("offers").EnumerateArray());
        Assert.Equal(0,await db.ScalarAsync("SELECT count(*) FROM market_quotes"));

        stub.EnabledForPayouts = true;
        Assert.Equal("ready",(await seller.Client.GetJsonAsync(Market)).Str("payoutStatus"));
        var before = stub.Calls.Count;
        var offers = (await client.PostJsonAsync(Quote,request,HttpStatusCode.OK)).GetProperty("offers");
        Assert.Equal(2,offers.GetArrayLength());
        Assert.DoesNotContain(stub.Calls.Skip(before),c => c.Path is "/v1/account" or "/v2/core/accounts/acct_creator");
        var price = offers.EnumerateArray().Single(o => o.Str("kind") == "sale");
        stub.Unreachable = true;
        Assert.Equal(2,(await client.PostJsonAsync(Quote,request,HttpStatusCode.OK)).GetProperty("offers").GetArrayLength());
        setup.Factory.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty((await client.PostJsonAsync(Quote,request,HttpStatusCode.OK)).GetProperty("offers").EnumerateArray());
        Assert.Equal("unavailable",(await seller.Client.GetJsonAsync(Market)).Str("payoutStatus"));
        stub.Unreachable = false;
        stub.EnabledForPayouts = false;
        Assert.DoesNotContain((await buyer.Client.GetJsonAsync(Market)).GetProperty("offers").EnumerateArray(),
            o => o.Str("resource") == work.Resource);
        var checkout = new {offer=price.Str("id"),revision=sale.Revision,termsVersion=price.Str("termsVersion"),
            attempt=stub.Order,adult=true,country="US"};
        var blocked = await buyer.Client.PostJsonAsync(Market+"/checkout",checkout,HttpStatusCode.Conflict);
        Assert.Equal("creator-unavailable",blocked.Code());
        Assert.Equal(0,await db.ScalarAsync("SELECT count(*) FROM market_orders"));
        Assert.DoesNotContain(stub.Calls,c => c.Path == "/v1/checkout/sessions");
    }
}
