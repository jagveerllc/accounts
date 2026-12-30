using System.Net;
using Accounts.Application.Administration;
using Accounts.Application.Commerce;
using Accounts.Tests.TestSupport;
using Xunit;

namespace Accounts.Tests.Database;

public partial class PostgresMarketplaceTests
{
    [PostgresFact]
    public async Task Creator_settlement_recovers_actual_costs_holds_small_balances_and_honors_the_original_refund_window()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), ProcessingFee = 88, Open=true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (seller, buyer, request) = await PayCreator(setup, stub, client);
        Assert.Equal(1712,await db.ScalarAsync("SELECT payable FROM market_payments"));
        Assert.Equal(200,await db.ScalarAsync("SELECT -operator_fee FROM market_journal"));
        Assert.Equal(88,await db.ScalarAsync("SELECT -processor_recovery FROM market_journal"));
        // The stub creates the charge an hour before confirmation.
        Assert.Equal(1,await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE paid_at>now()-interval '5 minutes'"));
        Assert.Equal(14,await db.ScalarAsync("SELECT extract(day FROM release_at-paid_at)::int FROM market_payments"));
        await db.ScalarAsync("UPDATE market_payments SET release_at=now()-interval '1 day',retry_at=now()");
        Assert.False(await Settle(setup));
        Assert.DoesNotContain(stub.Calls, c => c.Path == "/v1/transfers");
        await CreatorTest.Review(setup,"window","policy","0");
        var path = $"{Market}/orders/{stub.Order}/refund-request";
        await seller.Client.PostJsonAsync(path,null,HttpStatusCode.NotFound);
        await buyer.Client.PostJsonAsync(path,null,HttpStatusCode.Accepted);
        await buyer.Client.PostJsonAsync(path,null,HttpStatusCode.Accepted);
        Assert.Equal(1,await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='refund-request'"));
        Assert.Equal(1,await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE guaranteed_refund AND review"));
        var initial = (await buyer.Client.GetJsonAsync(Market+"/purchases")).EnumerateArray().Single().GetProperty("support");
        Assert.True(initial.GetProperty("can_add_details").GetBoolean());
        var details = new { reason = "details", message = "The final stage fails to load.", revision = initial.GetProperty("revision").GetInt32() };
        var supportPath = $"{Market}/orders/{stub.Order}/support";
        await buyer.Client.PostJsonAsync(supportPath, details, HttpStatusCode.Accepted);
        var updated = (await buyer.Client.GetJsonAsync(Market+"/purchases")).EnumerateArray().Single().GetProperty("support");
        Assert.Equal(initial.Str("due_at"), updated.Str("due_at"));
        Assert.False(updated.GetProperty("can_add_details").GetBoolean());
        await buyer.Client.PostJsonAsync(supportPath,
            new { details.reason, details.message, revision = updated.GetProperty("revision").GetInt32() }, HttpStatusCode.Conflict);
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        var page = await service.ListAsync("sub-operator","marketplace");
        var payment = page.Items.Single(i=>i.Values["kind"]=="payment");
        Assert.Equal("refund",Assert.Single(payment.Actions));
        Assert.Empty(page.Items.Single(i=>i.Values["kind"]=="refund-request").Actions);
        var refund = new AdminChange(payment.Id,payment.Revision,"Full refund within policy",Guid.NewGuid());
        (await service.SendAsync("sub-operator","marketplace.refund",refund)).EnsureSuccessStatusCode();
        var review = (await service.ListAsync("sub-finance","marketplace")).Items.Single(i=>i.Actions.Contains("approve"));
        var decision = new AdminChange(review.Id,review.Revision,"Confirmed receipt",Guid.NewGuid());
        (await service.SendAsync("sub-finance","marketplace.approve",decision)).EnsureSuccessStatusCode();
        (await service.SendAsync("sub-finance","marketplace.approve",decision)).EnsureSuccessStatusCode();
        Assert.Single(stub.Calls, c => c.Path == "/v1/refunds" && c.Body.Length > 0);
        Assert.Equal(1,await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE refunded=gross AND NOT entitled AND NOT review AND payable=0"));
        Assert.Equal(0,await db.ScalarAsync("SELECT sum(operator_fee+processor_recovery)::bigint FROM market_journal"));
        Assert.False((await client.PostJsonAsync(Quote,request,HttpStatusCode.OK)).GetProperty("granted").GetBoolean());

        Assert.Equal(1, await RefundNotices(db));
        Assert.EndsWith("is refunded", (await Notices(setup)).Last().Content.Subject);
        // The provider initially confirmed the refund, then reported failure after the window.
        await db.ScalarAsync("""
            UPDATE market_payments SET paid_at=paid_at-interval '20 days';
            UPDATE market_audit SET created_at=created_at-interval '20 days' WHERE action='refund-request'
            """);
        stub.RefundStatus = "failed";
        await Changed(setup);
        await Changed(setup);
        Assert.Equal(2, await RefundNotices(db));
        Assert.Equal(1, await db.ScalarAsync("""
            SELECT count(*) FROM "NotificationEmails" WHERE "IdempotencyKey" LIKE 'marketplace:refund:%:confirmed'
              AND "DroppedAt" IS NOT NULL AND "Content" IS NULL
            """));
        Assert.Equal(1, await db.ScalarAsync("""
            SELECT count(*) FROM "NotificationEmails" WHERE "IdempotencyKey" LIKE 'marketplace:refund:%:corrected'
              AND "DroppedAt" IS NULL AND "Content" LIKE '%reversed%'
            """));
        Assert.Equal(1, await db.ScalarAsync("""
            SELECT count(*) FROM market_payments p JOIN market_audit a ON p.charge=a.reference
            WHERE a.action='refund-request' AND p.refund_requested_at=a.created_at AND refund_notice='corrected'
            """));
        Assert.Equal(1,await db.ScalarAsync("""
            SELECT count(*) FROM market_payments WHERE guaranteed_refund AND review AND payable=1712
              AND paid_at<now()-interval '19 days' AND refund_requested_at IS NOT NULL
            """));
        Assert.Equal(1,await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='refund-reopened'"));
        var queue = await service.ListAsync("sub-operator","marketplace");
        Assert.Empty(queue.Items.Single(i=>i.Values["kind"]=="refund-request").Actions);
        Assert.Equal("refund",Assert.Single(queue.Items.Single(i=>i.Values["kind"]=="payment").Actions));
        var receipt = (await buyer.Client.GetJsonAsync(Market+"/purchases")).EnumerateArray().Single();
        Assert.Equal("reopened",receipt.Str("refund_status"));
        Assert.Equal("refund",receipt.GetProperty("support").Str("reason"));
        Assert.True(receipt.GetProperty("refund_guaranteed").GetBoolean());
        Assert.Single(stub.Calls, c => c.Path == "/v1/refunds" && c.Body.Length > 0);
    }

    private static async Task<(TestUser Seller, TestUser Buyer, QuoteRequest Request)> PayCreator(
        BillingSetup setup, MarketplaceStub stub, HttpClient client)
    {
        var seller = new TestUser(setup.Factory,"Applicant");
        await CreatorTest.Enroll(setup,seller);
        var work = await PublishWork(setup,client,Work(await seller.PersonalIdAsync(),seller.Sub));
        var buyer = new TestUser(setup.Factory,"Reader");
        await buyer.MeAsync();
        var request = new QuoteRequest(work.Product,work.Resource,work.Version,buyer.Sub);
        var price = (await client.PostJsonAsync(Quote,request,HttpStatusCode.OK)).GetProperty("offers").EnumerateArray().Single();
        await buyer.Client.PostJsonAsync(Market+"/checkout",new
        {
            offer = price.Str("id"),revision = price.GetProperty("revision").GetInt32(),attempt=stub.Order,
            termsVersion=price.Str("termsVersion"),adult=true,country="US"
        },HttpStatusCode.OK);
        stub.Open = false;
        await Pay(setup,stub);
        return (seller, buyer, request);
    }

    [PostgresFact]
    public async Task Creator_settlement_qualifies_the_whole_eligible_balance_before_the_first_transfer()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), ProcessingFee = 88, Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        await PayCreator(setup, stub, client);
        // Simulate another accrued share with reconciliation due later. A held
        // payment must never qualify either share for early release.
        await db.ScalarAsync("""
            UPDATE market_payments SET release_at=now()-interval '1 day', retry_at=now();
            INSERT INTO market_payments(charge,order_id,currency,gross,tax,refunded,disputed,payable,paid_at,
                release_at,review,entitled,retry_at)
              SELECT 'ch_other',order_id,currency,gross,tax,refunded,disputed,payable,paid_at,
                release_at,true,entitled,now()+interval '1 day' FROM market_payments
            """);
        Assert.False(await Settle(setup));
        Assert.Equal(0, await db.ScalarAsync("SELECT count(payout_qualified_at) FROM market_payments"));
        await db.ScalarAsync("UPDATE market_payments SET review=false WHERE charge='ch_other'");
        Assert.True(await Settle(setup));
        Assert.Equal(2, await db.ScalarAsync("SELECT count(payout_qualified_at) FROM market_payments"));
        Assert.Equal(1712, await db.ScalarAsync("SELECT transferred FROM market_payments WHERE charge='ch_story'"));
        Assert.Equal("1712", Assert.Single(stub.Calls, c => c.Path == "/v1/transfers").Field("amount"));
    }

    [PostgresFact]
    public async Task Creator_settlement_final_chargeback_clears_a_guaranteed_request_without_a_second_refund()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), ProcessingFee = 88, Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (_, buyer, _) = await PayCreator(setup, stub, client);
        var path = $"{Market}/orders/{stub.Order}/refund-request";
        await buyer.Client.PostJsonAsync(path, null, HttpStatusCode.Accepted);
        foreach (var status in new[] { "needs_response", "lost" })
        {
            stub.DisputeStatus = status;
            await setup.SendEventAsync("charge.dispute." + (status == "lost" ? "closed" : "created"),
                new { id = "dp_story", @object = "dispute", charge = "ch_story" });
            Assert.True(await Process(setup));
            Assert.Equal(status == "lost" ? 0 : 1,
                await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE guaranteed_refund AND review"));
        }
        await buyer.Client.PostJsonAsync(path, null, HttpStatusCode.NotFound);
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        var page = await service.ListAsync("sub-operator", "marketplace");
        Assert.DoesNotContain(page.Items, i => i.Values["kind"] == "refund-request");
        Assert.DoesNotContain(stub.Calls, c => c.Path == "/v1/refunds" && c.Body.Length > 0);
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE NOT entitled AND NOT review AND payable=0"));
    }

    [PostgresFact]
    public async Task Creator_settlement_final_small_balance_requires_a_stopped_seller_maturity_and_independent_review()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), ProcessingFee = 88, Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (seller, _, _) = await PayCreator(setup, stub, client);
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        await CreatorTest.Review(setup, "suspend", await seller.AccountIdAsync(), "Seller requested closure.");
        Assert.DoesNotContain((await service.ListAsync("sub-operator","balances")).Items,i => i.Actions.Contains("qualify"));
        await db.ScalarAsync("UPDATE market_payments SET release_at=now()-interval '1 day',retry_at=now()");
        Assert.False(await Settle(setup));
        var balance = Assert.Single((await service.ListAsync("sub-operator","balances")).Items,i => i.Actions.Contains("qualify"));
        var proposal = new AdminChange(balance.Id,balance.Revision,"Final share after closure",Guid.NewGuid());
        (await service.SendAsync("sub-operator","balances.qualify",proposal)).EnsureSuccessStatusCode();
        Assert.False(await Settle(setup));
        var row = (await service.ListAsync("sub-finance","balances")).Items.Single(i => i.Actions.Contains("approve"));
        var approval = new AdminChange(row.Id,row.Revision,"Confirmed closure",Guid.NewGuid());
        (await service.SendAsync("sub-finance","balances.approve",approval)).EnsureSuccessStatusCode();
        Assert.True(await Settle(setup));
        Assert.Equal(1712, await db.ScalarAsync("SELECT transferred FROM market_payments"));
    }
}
