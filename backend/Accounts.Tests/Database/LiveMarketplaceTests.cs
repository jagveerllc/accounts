using System.Net;
using Accounts.Application.Administration;
using Accounts.Application.Commerce;
using Accounts.Application.Common;
using Accounts.Infrastructure.Commerce;
using Accounts.Tests.TestSupport;

namespace Accounts.Tests.Database;

public sealed class LiveMarketplaceTests
{
    private static AdministrationGrant[] Staff() =>
    [
        new() { Subject = "sub-clerk", Permissions = ["marketplace.read", "marketplace.retry"] },
        new() { Subject = "sub-finance", Permissions = ["marketplace.read", "marketplace.retry", "marketplace.approve"] }
    ];

    [Fact]
    public void Production_review_requires_separate_grants_exact_context_and_one_pinned_manifest()
    {
        var approval = new LiveMarketplaceApproval
        {
            InstallationId = "studio", PlatformAccount = "acct_platform", ApprovalId = "CHG-82", Actions = ["retry"]
        };
        var admin = new AdministrationOptions { Enabled = true, ManageMarketplace = true, Grants = Staff() };
        var market = new MarketplaceOptions { Enabled = true, Live = true, InstallationId = "studio", PlatformAccount = "acct_platform" };
        var app = new AppOptions { Environment = AppEnvironment.Production, PublicUrl = "https://account.example.com" };
        bool Valid() => approval.Permitted(admin, market, app);
        Assert.True(Valid());
        var definition = MarketplaceResource.Describe(approval);
        Assert.Equal(["retry", "approve", "reject"], definition.Actions.Select(a => a.Id));
        Assert.NotEqual(MarketplaceResource.Definition, definition);
        approval.ApprovalId = "CHG-83";
        Assert.NotEqual(definition.Description, MarketplaceResource.Describe(approval).Description);
        app.Environment = AppEnvironment.Staging;
        Assert.False(Valid());
        app.Environment = AppEnvironment.Production;
        market.Live = false;
        Assert.False(Valid());
        market.Live = true;
        approval.PlatformAccount = "acct_other";
        Assert.False(Valid());
        approval.PlatformAccount = market.PlatformAccount;
        approval.InstallationId = "other";
        Assert.False(Valid());
        approval.InstallationId = market.InstallationId;
        admin.Grants = [Staff()[1]];
        Assert.False(Valid());
        admin.Grants = Staff();
        approval.Actions = ["retry", "refund"];
        Assert.False(Valid());
        approval.Actions = ["approve"];
        Assert.False(approval.Valid());
    }

    [PostgresFact]
    public async Task Existing_live_database_is_required_and_unlinked_events_cannot_move_money()
    {
        var settings = ProviderRequests.Settings(Staff());
        settings["Administration:ManageMarketplace"] = "true";
        settings["App:Environment"] = "Production";
        settings["App:PublicUrl"] = "https://account.example.com";
        settings["Stripe:ApiKey"] = "rk_live_fixture";
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub
        {
            ProviderSettings = settings, Policy = o =>
            {
                o.Live = true;
                o.PublishableKey = "pk_live_fixture";
                o.AcceptOrders = o.ReleaseTransfers = false;
            }
        };
        async Task Blocked(string expected)
        {
            await using var setup = stub.Start(db);
            var failure = Assert.Throws<InvalidOperationException>(() => setup.Factory.CreateClient());
            Assert.Contains(expected, failure.Message);
        }
        await Blocked("explicit live approval");
        const string key = "Administration:LiveMarketplace:";
        settings[key + "InstallationId"] = "studio";
        settings[key + "PlatformAccount"] = "acct_platform";
        settings[key + "ApprovalId"] = "CHG-82";
        settings[key + "Actions:0"] = "retry";
        await Blocked("Marketplace database");
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_binding"));
        await db.ScalarAsync("INSERT INTO market_binding VALUES(true,'studio','acct_platform',false)");
        await Blocked("Marketplace database");
        await db.ScalarAsync("""
            UPDATE market_binding SET live=true;
            INSERT INTO market_inbox(event_id,attempts,retry_at) VALUES('evt_late',20,now());
            """);
        await using var active = stub.Start(db);
        var clerk = new TestUser(active.Factory, "clerk");
        var finance = new TestUser(active.Factory, "finance");
        await clerk.MeAsync();
        await finance.MeAsync();
        var config = (await clerk.Client.GetJsonAsync("/api/config")).GetProperty("settings");
        Assert.True(config.GetProperty("marketplaceDelegated").GetBoolean());
        Assert.DoesNotContain("CHG-82", config.GetRawText());
        var api = new ProviderRequests(active.Factory.CreateClient());
        Assert.Contains("LIVE marketplace", await api.ManifestAsync(clerk.Sub));
        var item = (await api.ListAsync(clerk.Sub, "marketplace")).Items.Single(i => i.Values["kind"] == "event");
        Assert.Empty(item.Actions);
        var retry = new AdminChange(item.Id, item.Revision, "Investigated", Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Conflict, (await api.SendAsync(clerk.Sub, "marketplace.retry", retry)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync(finance.Sub, "marketplace.retry", retry)).StatusCode);
        Assert.Equal(20, await db.ScalarAsync("SELECT attempts FROM market_inbox WHERE event_id='evt_late'"));
        Assert.Empty(stub.Calls);
    }
}
