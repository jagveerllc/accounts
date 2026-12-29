using System.Net;
using System.Net.Http.Json;
using Accounts.Application.Administration;
using Accounts.Tests.TestSupport;

namespace Accounts.Tests.Database;

public partial class PostgresMarketplaceTests
{
    [PostgresFact]
    public async Task Marketplace_decisions_require_independent_approval_and_cannot_refund_twice()
    {
        var settings = ProviderRequests.Settings(
            new() { Subject = "sub-finance", Permissions = ["marketplace.read", "marketplace.refund", "marketplace.approve"] },
            new() { Subject = "sub-operator", Permissions = ["marketplace.read", "marketplace.refund", "marketplace.approve"] },
            new() { Subject = "sub-creator", Permissions = ["marketplace.read", "marketplace.refund", "marketplace.approve"] },
            new() { Subject = "sub-agent", Permissions = ["marketplace.read"] });
        settings["Administration:ManageMarketplace"] = "true";
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = settings };
        await using var setup = stub.Start(db);
        var buyer = await Purchase(setup, stub);
        await Pay(setup, stub);
        await SettleNow(setup, db);
        await db.ScalarAsync("UPDATE market_payments SET review=true,hold='overlap',review_since=now()");
        var admin = new TestUser(setup.Factory, "operator");
        var finance = new TestUser(setup.Factory, "finance");
        await finance.MeAsync();
        await new TestUser(setup.Factory, "agent").MeAsync();
        Assert.False((await admin.Client.GetJsonAsync(Market)).GetProperty("admin").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.GetAsync(Market + "/operator")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.PostAsJsonAsync(Held + "/refund", new { })).StatusCode);
        Assert.True((await buyer.Client.GetJsonAsync(Market)).GetProperty("orders").GetArrayLength() > 0);
        var provider = new ProviderRequests(setup.Factory.CreateClient());
        Assert.Contains("Marketplace review", await provider.ManifestAsync(admin.Sub));
        var payment = (await provider.ListAsync(admin.Sub, "marketplace")).Items.Single(i => i.Values["kind"] == "payment");
        var refund = new AdminChange(payment.Id, payment.Revision, "Duplicate", Guid.NewGuid());
        foreach (var actor in new[] { "sub-agent", "sub-creator" })
            Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(actor, "marketplace.refund", refund)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await provider.SendAsync(admin.Sub, "marketplace.refund", refund with { Revision = "stale" })).StatusCode);
        (await provider.SendAsync(admin.Sub, "marketplace.refund", refund)).EnsureSuccessStatusCode();
        Assert.True(await Granted(setup));
        var review = (await provider.ListAsync(finance.Sub, "marketplace")).Items.Single(i => i.Values["kind"] == "Review");
        Assert.Contains("approve", review.Actions);
        Assert.Contains("ch_story", review.Values["details"]);
        var approve = new AdminChange(review.Id, review.Revision, "Provider confirmed", Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(admin.Sub, "marketplace.approve", approve)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync("sub-creator", "marketplace.approve", approve)).StatusCode);
        (await provider.SendAsync(finance.Sub, "marketplace.approve", approve)).EnsureSuccessStatusCode();
        (await provider.SendAsync(finance.Sub, "marketplace.approve", approve)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await provider.SendAsync(finance.Sub, "marketplace.approve",
            approve with { RequestId = Guid.NewGuid() })).StatusCode);
        Assert.Single(stub.Calls, c => c.Path == "/v1/refunds" && c.Body.Length > 0);
        Assert.False(await Granted(setup));
        Assert.Equal(3, await db.ScalarAsync("""SELECT count(*) FROM "StaffDecisions" WHERE "Resource"='marketplace'"""));
    }
}
