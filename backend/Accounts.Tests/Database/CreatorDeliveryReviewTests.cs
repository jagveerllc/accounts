using System.Net;
using Accounts.Application.Administration;
using Accounts.Tests.TestSupport;

namespace Accounts.Tests.Database;

public partial class PostgresMarketplaceTests
{
    [PostgresFact]
    public async Task Creator_delivery_review_an_existing_payment_is_reachable_behind_two_hundred_older_items()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (_, buyer, work) = await PayCreator(setup, stub, client);
        await buyer.Client.PostJsonAsync($"{Market}/orders/{stub.Order}/refund-request", null, HttpStatusCode.Accepted);
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        async Task<AdminItem> Payment(string query) => Assert.Single(
            (await service.ListAsync("sub-operator", "marketplace", query, "payments")).Items, i => Kind(i) == "payment");
        var canonical = await Payment("ch_story");
        await db.ScalarAsync("""
            INSERT INTO market_inbox(event_id,attempts,received_at)
            SELECT 'evt_old_'||i,20,now()-interval '10 days' FROM generate_series(1,200) i
            """);
        var held = await Payment(work.Product + " " + work.Resource);
        Assert.Equal((canonical.Id, canonical.Revision), (held.Id, held.Revision));
        Assert.Equal(canonical.Revision, (await Payment("ch_story")).Revision);
        Assert.Equal(canonical.Revision, (await Payment(stub.Order.ToString())).Revision);
        Assert.Equal("refund", Assert.Single(held.Actions));
        var change = new AdminChange(held.Id, held.Revision, "Check original filing", Guid.NewGuid());
        (await service.SendAsync("sub-operator", "marketplace.refund", change)).EnsureSuccessStatusCode();
        var proposal = Assert.Single((await service.ListAsync("sub-finance", "marketplace", view: "requests")).Items);
        Assert.Contains("approve", proposal.Actions);
        var approved = new AdminChange(proposal.Id, proposal.Revision, "Checked remaining balance", Guid.NewGuid());
        for (var i = 0; i < 2; i++)
            (await service.SendAsync("sub-finance", "marketplace.approve", approved)).EnsureSuccessStatusCode();
        Assert.Single(stub.Calls, c => c.Path == "/v1/refunds" && c.Body.Length > 0);
    }

    [PostgresFact]
    public async Task Creator_delivery_review_checks_a_released_partial_refund_and_only_the_remainder_can_be_refunded()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(alone: true), Open = true, Tax = 100 };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (_, _, work) = await PayCreator(setup, stub, client);
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        stub.Refunded = 500;
        await Changed(setup);
        await Decide(service, "marketplace", "release", "ch_story");
        await db.ScalarAsync("UPDATE market_listings SET state='paused'");
        var query = work.Product + " " + work.Resource;
        async Task<AdminItem> Find() => Assert.Single((await service.ListAsync("sub-operator", "marketplace", query, "payments")).Items);
        var row = await Find();
        Assert.Equal("loss", Assert.Single(row.Actions));
        Assert.Equal(("Refunded in part", "$21.00, $5.00 refunded"), (row.Values["state"], row.Values["amount"]));
        AdminChange Review(AdminItem item) => new(item.Id, item.Revision, "Confirmed retirement", Guid.NewGuid(),
            new() { ["evidence"] = "retired-212" });
        stub.Refunded = 600;
        Assert.Equal(HttpStatusCode.Conflict, (await service.SendAsync("sub-operator", "marketplace.loss", Review(row))).StatusCode);
        stub.Refunded = 500;
        var review = Review(await Find());
        for (var i = 0; i < 2; i++)
            (await service.SendAsync("sub-operator", "marketplace.loss", review)).EnsureSuccessStatusCode();
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE refunded=500 AND hold='delivery'"));
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_support_cases"));
        Assert.DoesNotContain(stub.Calls, c => c.Path == "/v1/refunds" && c.Body.Length > 0);
        var held = await Find();
        var refund = new AdminChange(held.Id, held.Revision, "Return remainder", Guid.NewGuid());
        for (var i = 0; i < 2; i++)
            (await service.SendAsync("sub-operator", "marketplace.refund", refund)).EnsureSuccessStatusCode();
        Assert.Equal("1600", Assert.Single(stub.Calls, c => c.Path == "/v1/refunds" && c.Body.Length > 0).Field("amount"));
        Assert.Equal("Refunded", (await Find()).Values["state"]);
    }

    [PostgresFact]
    public async Task Creator_delivery_review_preserves_a_day_15_denial_and_final_appeal_and_moves_no_money()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(alone: true), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (_, buyer, work) = await PayCreator(setup, stub, client);
        var path = $"{Market}/orders/{stub.Order}";
        await db.ScalarAsync("UPDATE market_payments SET paid_at=now()-interval '15 days'");
        await buyer.Client.PostJsonAsync(path + "/refund-request", null, HttpStatusCode.Accepted);
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        await Decide(service, "marketplace", "resolve", "ch_story", new() { ["message"] = "Outside the window" });
        await buyer.Client.PostJsonAsync(path + "/support", new { reason = "purchase", message = "I can’t play it.", revision = 0 }, HttpStatusCode.Accepted);
        await Decide(service, "marketplace", "close", stub.Order.ToString(), new() { ["message"] = "You can still play." });
        var appeal = new { reason = "appeal", message = "Please review my order.", revision = 2 };
        await buyer.Client.PostJsonAsync(path + "/support", appeal, HttpStatusCode.Accepted);
        await Decide(service, "marketplace", "close", stub.Order.ToString(), new() { ["message"] = "Access is working." });

        var query = work.Product + " " + work.Resource;
        async Task<AdminItem> Find() => Assert.Single((await service.ListAsync("sub-operator", "marketplace", query, "payments")).Items);
        Assert.Empty((await Find()).Actions); // A replacement is still on sale.
        await db.ScalarAsync("UPDATE market_listings SET state='paused'");
        var row = await Find();
        Assert.Equal("loss", Assert.Single(row.Actions));
        Assert.Contains("Refund declined: Outside the window", row.Values["happened"]);
        Assert.Contains("Answer: Access is working.", row.Values["happened"]);
        Assert.Equal(("Paid", ""), (row.Values["state"], row.Values["message"]));
        async Task<HttpResponseMessage> Submit(string evidence, string reason = "Title permanently retired")
        {
            var item = await Find();
            return await service.SendAsync("sub-operator", "marketplace.loss",
                new AdminChange(item.Id, item.Revision, reason, Guid.NewGuid(), new() { ["evidence"] = evidence }));
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await Submit("temporary-hide")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Submit("retired-123", "")).StatusCode);
        stub.Refunded = 2000;
        Assert.Equal(HttpStatusCode.Conflict, (await Submit("retired-123")).StatusCode);
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE review"));
        stub.Refunded = 0;
        (await Submit("retired-123")).EnsureSuccessStatusCode();
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE review AND hold='delivery' AND refunded=0"));
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_support_history WHERE status='final'"));
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_support_cases WHERE status='final' AND due_at IS NULL"));
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='resolve-refund' AND note='Outside the window'"));
        Assert.Contains("refund", (await Find()).Actions);
        await Decide(service, "marketplace", "release", "ch_story");
        Assert.Equal(HttpStatusCode.Conflict, (await Submit("retired-123")).StatusCode);
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='delivery-review'"));
        await buyer.Client.PostJsonAsync(path + "/refund-request", null, HttpStatusCode.Conflict);
        await buyer.Client.PostJsonAsync(path + "/support", appeal with { revision = 4 }, HttpStatusCode.Conflict);
        Assert.DoesNotContain(stub.Calls, c => c.Path == "/v1/refunds" && c.Body.Length > 0);
    }

    [PostgresFact]
    public async Task Creator_delivery_review_pages_across_releases_and_rechecks_late_captures_and_ownership()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (seller, _, work) = await PayCreator(setup, stub, client);
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        var query = work.Product + " " + work.Resource;
        await db.ScalarAsync("""
            UPDATE market_listings SET state='paused';
            INSERT INTO market_orders(id,buyer,seller,product,resource,kind,offer,terms,closed)
            SELECT gen_random_uuid(),buyer,seller,product,resource,CASE WHEN i>20 THEN 'tip' ELSE 'sale' END,
                offer,jsonb_set(terms,'{creator,version}','"next"'),true
            FROM market_orders CROSS JOIN generate_series(1,125) i
            """);
        var first = await service.ListAsync("sub-operator", "marketplace", query, "payments");
        Assert.Equal(20, first.Items.Length);
        Assert.Equal("20", first.NextCursor);
        Assert.Empty((await service.ListAsync("sub-operator", "marketplace", "other " + work.Resource)).Items);
        Assert.Empty((await service.ListAsync("sub-operator", "marketplace", query[..^1])).Items);
        var last = await service.ListAsync("sub-operator", "marketplace", query, "payments", first.NextCursor);
        var paid = Assert.Single(last.Items);
        Assert.Contains("loss", paid.Actions);
        Assert.Null(last.NextCursor);
        var pending = first.Items[0];
        Assert.Contains("version next", pending.Values["details"]);
        Assert.Equal("Not paid", pending.Values["state"]);
        Assert.Empty(pending.Actions);
        Assert.Empty((await service.ListAsync(seller.Sub, "marketplace", paid.Id)).Items.Single().Actions);
        var change = new AdminChange(paid.Id, paid.Revision, "Permanent legal removal", Guid.NewGuid(),
            new() { ["evidence"] = "legal-345" });
        Assert.Equal(HttpStatusCode.Forbidden, (await service.SendAsync(seller.Sub, "marketplace.loss", change)).StatusCode);
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_support_cases"));
        await db.ScalarAsync("""
            INSERT INTO market_payments(charge,order_id,currency,gross,tax,refunded,disputed,payable,paid_at,release_at,review,entitled)
            SELECT 'ch_late',id,'usd',2000,0,0,0,1800,now(),now(),false,true
            FROM market_orders WHERE kind='sale' ORDER BY created_at DESC,id DESC LIMIT 1
            """);
        async Task<AdminItem> Late() => (await service.ListAsync("sub-operator", "marketplace", query, "payments")).Items[0];
        Assert.Contains("loss", (await Late()).Actions);
        await db.ScalarAsync("UPDATE market_payments SET disputed=300,refunded=500 WHERE charge='ch_late'");
        Assert.Equal("$20.00, $5.00 refunded, $3.00 disputed", (await Late()).Values["amount"]);
        Assert.Empty((await Late()).Actions);
        await db.ScalarAsync("UPDATE market_payments SET disputed=0,refunded=gross,payable=0 WHERE charge='ch_late'");
        Assert.Equal("Refunded", (await Late()).Values["state"]);
        Assert.Empty((await Late()).Actions);
    }
}
