using System.Net;
using Accounts.Application.Administration;
using Accounts.Tests.TestSupport;
using Xunit;

namespace Accounts.Tests.Database;

public partial class PostgresMarketplaceTests
{
    [PostgresFact]
    public async Task A_dispute_waits_for_the_operator_only_while_Stripe_takes_an_answer()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        await PayCreator(setup, stub, client);
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        async Task<AdminItem[]> ToDecide() => (await service.ListAsync("sub-operator", "marketplace", view: "records")).Items;
        Assert.Empty(await ToDecide());

        stub.DisputeStatus = "needs_response";
        await Changed(setup);
        var row = Assert.Single(await ToDecide());
        Assert.StartsWith("2031-02-03T00:00:00", row.Values["due"]);
        Assert.Contains("Answer in Stripe’s Dashboard", row.Values["details"] + row.Values["state"]);

        // It has an answer: the bank decides now, and the payment says so.
        stub.DisputeStatus = "under_review";
        await Changed(setup);
        Assert.Empty(await ToDecide());
        var payment = Assert.Single((await service.ListAsync("sub-operator", "marketplace", view: "payments")).Items);
        Assert.Equal((row.Id, ""), (payment.Id, payment.Values["due"]));
        Assert.Contains("The buyer’s bank is deciding", payment.Values["details"] + payment.Values["state"]);
    }

    [PostgresFact]
    public async Task Creator_settlement_reconciles_overlap_with_evidence_and_reopens_after_reversal()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), DisputeAmount = 500, Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (_, buyer, _) = await PayCreator(setup, stub, client);
        var path = $"{Market}/orders/{stub.Order}/refund-request";
        await buyer.Client.PostJsonAsync(path, null, HttpStatusCode.Accepted);
        stub.DisputeStatus = "lost";
        stub.Refunded = 1500;
        await Changed(setup);

        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        async Task<AdminChange> Request(string evidence)
        {
            var page = await service.ListAsync("sub-operator", "marketplace");
            var row = page.Items.Single(i => Kind(i) == "payment");
            Assert.Equal("reconcile", Assert.Single(row.Actions));
            return new AdminChange(row.Id, row.Revision, "Checked provider evidence", Guid.NewGuid(),
                new() { ["remedy"] = evidence });
        }
        async Task<AdminChange> Propose(string evidence)
        {
            var proposed = await Request(evidence);
            (await service.SendAsync("sub-operator", "marketplace.reconcile", proposed)).EnsureSuccessStatusCode();
            var review = (await service.ListAsync("sub-finance", "marketplace")).Items.Single(i => i.Actions.Contains("approve"));
            Assert.Contains(evidence, review.Values["details"]);
            return new AdminChange(review.Id, review.Revision, "Confirmed distinct credits", Guid.NewGuid());
        }

        foreach (var invalid in new[] { "2000", "1400 case_1", "2001 case_1" })
            Assert.Equal(HttpStatusCode.BadRequest, (await service.SendAsync("sub-operator", "marketplace.reconcile",
                await Request(invalid))).StatusCode);

        // Verify provider state again at approval even before a webhook arrives.
        var stale = await Propose("2000 case_1");
        stub.Refunded = 1000;
        Assert.Equal(HttpStatusCode.Conflict, (await service.SendAsync("sub-finance", "marketplace.approve", stale)).StatusCode);
        Assert.Equal(0, await db.ScalarAsync("SELECT count(remedy_total) FROM market_payments"));
        stub.Refunded = 1500;
        var partial = await Propose("1500 case_2");
        (await service.SendAsync("sub-finance", "marketplace.approve", partial)).EnsureSuccessStatusCode();
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE remedy_total=1500 AND guaranteed_refund AND review"));

        // A second independent review establishes that the two credits were separate.
        var decision = await Propose("2000 case_3");
        for (var replay = 0; replay < 2; replay++)
            (await service.SendAsync("sub-finance", "marketplace.approve", decision)).EnsureSuccessStatusCode();
        await Changed(setup);
        Assert.Equal(1, await db.ScalarAsync("""
            SELECT count(*) FROM market_payments WHERE remedy_total=gross AND refunded=1500 AND disputed=500
                AND NOT review AND NOT entitled AND NOT guaranteed_refund AND payable=0
            """));
        Assert.Equal(0, await db.ScalarAsync("SELECT sum(cash)::bigint FROM market_journal"));
        Assert.Equal(0, await RefundNotices(db));
        Assert.Equal(2, await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='reconcile-dispute'"));
        Assert.DoesNotContain((await service.ListAsync("sub-operator", "marketplace", view: "records")).Items, i => Kind(i) == "payment");
        await buyer.Client.PostJsonAsync(path, null, HttpStatusCode.NotFound);
        // Replacing a failed credit with a different one of the same value invalidates the old evidence.
        stub.RefundId = "re_replacement";
        await Changed(setup);
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE remedy_total IS NULL AND guaranteed_refund AND review"));
        var conflict = await Request("2000 case_4");
        await db.ScalarAsync("""
            INSERT INTO "WorkspaceMembers" ("WorkspaceId","AccountId","Role","JoinedAt")
            SELECT l.workspace_id,a."Id",'Member',now() FROM market_listings l CROSS JOIN "Accounts" a
            WHERE a."Sub"='sub-operator'
            """);
        Assert.Equal(HttpStatusCode.Forbidden, (await service.SendAsync("sub-operator", "marketplace.reconcile", conflict)).StatusCode);
        stub.Refunded = 0;
        await Changed(setup);
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE remedy_total IS NULL AND guaranteed_refund AND review"));
        Assert.DoesNotContain(stub.Calls, c => c.Path == "/v1/refunds" && c.Body.Length > 0);
    }
}
