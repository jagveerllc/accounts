using System.Net;
using System.Security.Cryptography;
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
        Assert.Equal(["close", "reply", "qualify", "absorb", "retry", "approve", "reject"], definition.Actions.Select(a => a.Id));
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
        admin.SoleOperator = true;
        Assert.True(Valid());
        admin.SoleOperator = false;
        admin.Grants = Staff();
        approval.Actions = ["retry", "refund"];
        Assert.False(Valid());
        approval.Actions = ["approve"];
        Assert.False(approval.Valid());
    }

    [PostgresFact]
    public async Task Delegated_test_installation_checks_database_before_baseline_and_retirement_without_workers()
    {
        var settings = ProviderRequests.Settings(Staff());
        settings["Administration:ManageMarketplace"] = "true";
        settings["Administration:ManageAccess"] = "true";
        settings["Administration:ManageIdentity"] = "true";
        settings["Administration:Catalog:Environment"] = "test";
        settings["Administration:Catalog:StripeAccount"] = "acct_fixture";
        settings["Marketplace:Enabled"] = "true";
        settings["Marketplace:Live"] = "false";
        settings["Marketplace:InstallationId"] = "studio";
        settings["Marketplace:PlatformAccount"] = "acct_fixture";
        settings["Marketplace:OperatorCountry"] = "US";
        settings["Marketplace:PublishableKey"] = "pk_test_fixture";
        settings["ProfileSupport:Enabled"] = "true";
        settings["ProfileSupport:RetireLegacy"] = "true";
        settings["ProfileSupport:Origin"] = "https://internal.test";
        settings["ProfileSupport:PublicOrigin"] = "https://support.test";
        foreach (var key in new[] { "ServiceKey", "OwnerKey", "ReviewerKey" })
            settings["ProfileSupport:" + key] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await using var existing = TemporaryDatabase.Create();
        await using (var seed = new AccountsApiFactory(postgresConnectionString: existing.ConnectionString))
            using (seed.CreateClient()) { }
        await existing.ScalarAsync("INSERT INTO market_binding VALUES(true,'studio','acct_fixture',true)");
        const string baseline = """SELECT count(*) FROM "CatalogJournal" """;
        const string retirement = """SELECT count(*) FROM "StaffDecisions" WHERE "Resource"='moderation-cutover' """;
        await using (var rejected = BillingSetup.Create(settings, postgresConnectionString: existing.ConnectionString))
        {
            var error = Assert.Throws<InvalidOperationException>(() => rejected.Factory.CreateClient());
            Assert.Contains("Marketplace database", error.Message);
        }
        Assert.Equal(1, await existing.ScalarAsync("SELECT count(*) FROM market_binding WHERE live"));
        Assert.Equal(0, await existing.ScalarAsync(baseline));
        Assert.Equal(0, await existing.ScalarAsync(retirement));

        // The same deployment settings are valid on an unbound test database, including a second start.
        await using var fresh = TemporaryDatabase.Create();
        for (var restart = 0; restart < 2; restart++)
        {
            await using var accepted = BillingSetup.Create(settings, postgresConnectionString: fresh.ConnectionString);
            using var client = accepted.Factory.CreateClient();
            Assert.Equal(1, await fresh.ScalarAsync("""
                SELECT count(*) FROM market_binding WHERE NOT live AND installation='studio' AND platform='acct_fixture'
                """));
            Assert.Equal(1, await fresh.ScalarAsync(baseline));
            Assert.Equal(1, await fresh.ScalarAsync(retirement));
        }
    }

    [PostgresFact]
    public async Task The_live_approval_claims_a_new_database_and_unlinked_events_cannot_move_money()
    {
        var settings = ProviderRequests.Settings(Staff());
        settings["Administration:ManageMarketplace"] = "true";
        settings["App:Environment"] = "Production";
        settings["App:PublicUrl"] = "https://account.example.com";
        settings["Stripe:ApiKey"] = "sk_live_fixture";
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
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_binding"));
        await db.ScalarAsync("INSERT INTO market_binding VALUES(true,'studio','acct_platform',false)");
        await Blocked("Marketplace database");
        await db.ScalarAsync("DELETE FROM market_binding");
        await using (var first = stub.Start(db))
            using (first.Factory.CreateClient()) { }
        Assert.Equal(1, await db.ScalarAsync("""
            SELECT count(*) FROM market_binding WHERE live AND installation='studio' AND platform='acct_platform'
            """));
        await db.ScalarAsync("INSERT INTO market_inbox(event_id,attempts,retry_at) VALUES('evt_late',20,now())");
        await using var active = stub.Start(db);
        var clerk = new TestUser(active.Factory, "clerk");
        var finance = new TestUser(active.Factory, "finance");
        await clerk.MeAsync();
        await finance.MeAsync();
        var config = (await clerk.Client.GetJsonAsync("/api/config")).GetProperty("settings");
        Assert.True(config.GetProperty("marketplaceDelegated").GetBoolean());
        Assert.DoesNotContain("CHG-82", config.GetRawText());
        var api = new ProviderRequests(active.Factory);
        Assert.Contains("Payments and refunds (live)", await api.ManifestAsync(clerk.Sub));
        var item = (await api.ListAsync(clerk.Sub, "marketplace")).Items.Single(i => i.Values["name"] == "A message from Stripe");
        Assert.Empty(item.Actions);
        var retry = new AdminChange(item.Id, item.Revision, "Investigated", Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Conflict, (await api.SendAsync(clerk.Sub, "marketplace.retry", retry)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync(finance.Sub, "marketplace.retry", retry)).StatusCode);
        api.ConsoleGrants[finance.Sub] = ["marketplace.read", "marketplace.retry"];
        api.ConsoleGrants[clerk.Sub] = ["marketplace.read", "marketplace.retry", "marketplace.approve"];
        foreach (var sub in new[] { finance.Sub, clerk.Sub })
            Assert.Equal(HttpStatusCode.Forbidden, (await api.SendAsync(sub, "marketplace.retry", retry)).StatusCode);
        Assert.Equal(20, await db.ScalarAsync("SELECT attempts FROM market_inbox WHERE event_id='evt_late'"));
        Assert.Empty(stub.Calls);
    }
}
