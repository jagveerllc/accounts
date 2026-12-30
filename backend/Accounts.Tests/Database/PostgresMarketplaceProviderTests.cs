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
            new() { Subject = "sub-finance", Permissions = ["marketplace.read", "marketplace.refund", "marketplace.approve", "marketplace.reject"] },
            new() { Subject = "sub-operator", Permissions = ["marketplace.read", "marketplace.refund", "marketplace.approve", "marketplace.reject"] },
            new() { Subject = "sub-creator", Permissions = ["marketplace.read", "marketplace.refund", "marketplace.approve", "marketplace.reject"] },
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
        await admin.MeAsync();
        await finance.MeAsync();
        await new TestUser(setup.Factory, "agent").MeAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.GetAsync(Market + "/operator")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.PostAsJsonAsync(Held + "/refund", new { })).StatusCode);
        Assert.True((await buyer.Client.GetJsonAsync(Market)).GetProperty("purchases").GetArrayLength() > 0);
        var provider = new ProviderRequests(setup.Factory);
        Assert.Contains("Payments and refunds", await provider.ManifestAsync(admin.Sub));
        var payment = (await provider.ListAsync(admin.Sub, "marketplace")).Items.Single(i => Kind(i) == "payment");
        Assert.Equal(("Story", "$20.00", "On hold: bought twice"), (payment.Values["name"], payment.Values["amount"], payment.Values["state"]));
        var refund = new AdminChange(payment.Id, payment.Revision, "Duplicate", Guid.NewGuid());
        foreach (var actor in new[] { "sub-agent", "sub-creator" })
            Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(actor, "marketplace.refund", refund)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await provider.SendAsync(admin.Sub, "marketplace.refund", refund with { Revision = "stale" })).StatusCode);
        (await provider.SendAsync(admin.Sub, "marketplace.refund", refund)).EnsureSuccessStatusCode();
        Assert.True(await Granted(setup));
        var review = (await provider.ListAsync(finance.Sub, "marketplace")).Items.Single(i => Kind(i) == "request");
        Assert.Contains("approve", review.Actions);
        Assert.Contains("ch_story", review.Values["details"]);
        async Task<string[]> Kinds(string view) => (await provider.ListAsync(finance.Sub, "marketplace", view: view)).Items
            .Select(Kind).Distinct().ToArray();
        Assert.Equal(["payment"], await Kinds("records"));
        Assert.Equal(["request"], await Kinds("requests"));
        Assert.Equal(["payment"], await Kinds("payments"));
        var approve = new AdminChange(review.Id, review.Revision, "Provider confirmed", Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(admin.Sub, "marketplace.approve", approve)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync("sub-creator", "marketplace.approve", approve)).StatusCode);
        foreach (var actor in new[] { admin.Sub, "sub-creator" })
            Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(actor, "marketplace.reject", approve)).StatusCode);
        await db.ScalarAsync("""
            INSERT INTO market_moves(id,charge,amount,review,retry_at)
            VALUES(gen_random_uuid(),'ch_story',1,true,now()+interval '1 hour')
            """);
        Assert.Empty(await Kinds("records"));
        Assert.Empty((await provider.ListAsync(finance.Sub, "marketplace", view: "payments")).Items.Single().Actions);
        Assert.DoesNotContain("approve", (await provider.ListAsync(finance.Sub, "marketplace", view: "requests")).Items.Single().Actions);
        Assert.Equal(HttpStatusCode.Conflict, (await provider.SendAsync(finance.Sub, "marketplace.approve", approve)).StatusCode);
        Assert.Equal(0, await db.ScalarAsync("""SELECT count(*) FROM "StaffDecisions" WHERE "Stage"='dispatch'"""));
        await db.ScalarAsync("DELETE FROM market_moves WHERE provider_id IS NULL");
        (await provider.SendAsync(finance.Sub, "marketplace.approve", approve)).EnsureSuccessStatusCode();
        (await provider.SendAsync(finance.Sub, "marketplace.approve", approve)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await provider.SendAsync(finance.Sub, "marketplace.approve",
            approve with { RequestId = Guid.NewGuid() })).StatusCode);
        Assert.Single(stub.Calls, c => c.Path == "/v1/refunds" && c.Body.Length > 0);
        Assert.False(await Granted(setup));
        // The request, and the approval that ended as Stripe's answer.
        Assert.Equal(2, await db.ScalarAsync("""SELECT count(*) FROM "StaffDecisions" WHERE "Resource"='marketplace'"""));
    }

    [PostgresFact]
    public async Task Ineligible_marketplace_retries_and_movements_wait_without_fencing_recovery()
    {
        static AdministrationGrant Grant(string sub) => new()
        {
            Subject = sub, Permissions = ["marketplace.read", "marketplace.check", "marketplace.confirm",
                "marketplace.retry", "marketplace.approve", "marketplace.reject"]
        };
        var settings = ProviderRequests.Settings(Grant("sub-clerk"), Grant("sub-finance"));
        settings["Administration:ManageMarketplace"] = "true";
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = settings };
        await using var setup = stub.Start(db);
        await Purchase(setup, stub);
        await Pay(setup, stub);
        await db.ScalarAsync("""
            INSERT INTO market_moves(id,charge,amount,review,retry_at)
            VALUES(gen_random_uuid(),'ch_story',1,true,now()+interval '1 hour');
            INSERT INTO market_inbox(event_id,attempts,retry_at)
            VALUES('evt_delay',20,now()+interval '1 hour')
            """);
        var clerk = new TestUser(setup.Factory, "clerk");
        var finance = new TestUser(setup.Factory, "finance");
        await clerk.MeAsync();
        await finance.MeAsync();
        var api = new ProviderRequests(setup.Factory);
        await api.ManifestAsync(clerk.Sub);
        static AdminChange Change(AdminItem item) => new(item.Id, item.Revision, "Reviewed", Guid.NewGuid());
        var found = (await api.ListAsync(clerk.Sub, "marketplace", view: "payments")).Items;
        var delayed = found.Single(i => Kind(i) == "event");
        Assert.Empty(delayed.Actions);
        Assert.Empty(found.Single(i => Kind(i) == "payment").Actions);
        Assert.Empty((await api.ListAsync(clerk.Sub, "marketplace", view: "records")).Items);
        Assert.Equal(HttpStatusCode.Conflict, (await api.SendAsync(clerk.Sub, "marketplace.retry", Change(delayed))).StatusCode);
        await db.ScalarAsync("UPDATE market_inbox SET retry_at='2020-01-01 00:00:00+00'; UPDATE market_moves SET retry_at=now()");
        var ready = (await api.ListAsync(clerk.Sub, "marketplace")).Items;
        Assert.Contains("check", ready.Single(i => Kind(i) == "payment").Actions);
        var retry = ready.Single(i => Kind(i) == "event");
        Assert.Contains("retry", retry.Actions);
        (await api.SendAsync(clerk.Sub, "marketplace.retry", Change(retry))).EnsureSuccessStatusCode();
        var review = (await api.ListAsync(finance.Sub, "marketplace")).Items.Single(i => Kind(i) == "request");
        // Simulate the worker moving retry_at just as the authorization commits. No payment call ran.
        await db.ScalarAsync("""
            CREATE FUNCTION pause_event() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                UPDATE market_inbox SET retry_at=now()+interval '1 hour' WHERE event_id='evt_delay';
                RETURN NEW;
            END $$;
            CREATE TRIGGER pause_event AFTER INSERT ON "StaffDecisions"
                FOR EACH ROW WHEN (NEW."Stage" = 'dispatch') EXECUTE FUNCTION pause_event()
            """);
        Assert.Equal(HttpStatusCode.Conflict,
            (await api.SendAsync(finance.Sub, "marketplace.approve", Change(review))).StatusCode);
        Assert.Equal(1, await db.ScalarAsync("""SELECT count(*) FROM "StaffDecisions" WHERE "Stage"='aborted'"""));
        await db.ScalarAsync("""
            DROP TRIGGER pause_event ON "StaffDecisions";
            UPDATE market_inbox SET retry_at='2020-01-01 00:00:00+00'
            """);
        var renewed = (await api.ListAsync(clerk.Sub, "marketplace")).Items.Single(i => Kind(i) == "event");
        Assert.NotEqual(retry.Revision, renewed.Revision);
        (await api.SendAsync(clerk.Sub, "marketplace.retry", Change(renewed))).EnsureSuccessStatusCode();
        var accepted = (await api.ListAsync(finance.Sub, "marketplace")).Items.Single(i => Kind(i) == "request");
        (await api.SendAsync(finance.Sub, "marketplace.approve", Change(accepted))).EnsureSuccessStatusCode();
        Assert.Equal(0, await db.ScalarAsync("SELECT attempts FROM market_inbox WHERE event_id='evt_delay'"));
    }
}
