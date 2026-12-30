using System.Net;
using Accounts.Application.Administration;
using Accounts.Application.Billing;
using Accounts.Tests.TestSupport;

namespace Accounts.Tests.Database;

public partial class PostgresMarketplaceTests
{
    private static async Task<ProviderRequests> ClosedSeller(BillingSetup setup, TemporaryDatabase db, MarketplaceStub stub)
    {
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (seller, _, _) = await PayCreator(setup, stub, client);
        await CreatorTest.Review(setup, "suspend", await seller.AccountIdAsync(), "Closing the seller account.");
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        await db.ScalarAsync("UPDATE market_payments SET release_at=now()-interval '1 day',retry_at=now()");
        var balance = Assert.Single((await service.ListAsync("sub-operator","marketplace")).Items,i => i.Actions.Contains("qualify"));
        var proposal = new AdminChange(balance.Id,balance.Revision,"Final earnings",Guid.NewGuid());
        (await service.SendAsync("sub-operator","marketplace.qualify",proposal)).EnsureSuccessStatusCode();
        var row = (await service.ListAsync("sub-finance","marketplace")).Items.Single(i => i.Actions.Contains("approve"));
        var approval = new AdminChange(row.Id,row.Revision,"Confirmed closure",Guid.NewGuid());
        (await service.SendAsync("sub-finance","marketplace.approve",approval)).EnsureSuccessStatusCode();
        Assert.True(await Settle(setup));
        await Balanced(db, 1712);
        await seller.Client.PostJsonAsync("/api/account/delete",new {confirmation=seller.Email},HttpStatusCode.NoContent);
        return service;
    }

    [PostgresFact]
    public async Task Creator_settlement_after_closure_reverses_verified_transfer_once_despite_a_lost_response()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), ProcessingFee = 88, Open = true };
        await using var setup = stub.Start(db);
        var service = await ClosedSeller(setup,db,stub);
        stub.Refunded = 2000;
        stub.DropReversalResponse = true;
        await Changed(setup);
        await Assert.ThrowsAsync<BillingProviderException>(()=>SettleNow(setup,db));
        Assert.DoesNotContain((await service.ListAsync("sub-finance","marketplace")).Items,i=>i.Actions.Contains("absorb"));
        await db.ScalarAsync("UPDATE market_moves SET retry_at=now() WHERE provider_id IS NULL");
        await SettleNow(setup,db);
        await SettleNow(setup,db,expected:false);
        await Balanced(db,0);
        var attempts = stub.Calls.Where(c=>c.Path=="/v1/transfers/tr_story/reversals").ToArray();
        Assert.Equal(2,attempts.Length);
        Assert.Equal(attempts[0],attempts[1]);
        Assert.Equal("1712",attempts[0].Field("amount"));
        Assert.Contains(stub.Calls,c=>c.Path=="/v1/transfers/tr_story");
        Assert.Equal(1,await db.ScalarAsync("SELECT count(*) FROM market_moves WHERE amount<0"));
        // A changed provider outcome must not authorize an outbound transfer after closure.
        stub.Refunded = 0;
        await Changed(setup);
        await SettleNow(setup,db,expected:false);
        Assert.Equal(1,await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE review AND hold='recovery'"));
        Assert.Single(stub.Calls,c=>c.Path=="/v1/transfers");
    }

    [PostgresFact]
    public async Task Creator_settlement_after_closure_refused_reversal_needs_two_people_to_book_a_reversible_loss()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), ProcessingFee = 88, Open = true };
        await using var setup = stub.Start(db);
        var service = await ClosedSeller(setup,db,stub);
        stub.DisputeStatus = "lost";
        stub.RefuseMoney = "balance_insufficient";
        await Changed(setup);
        await SettleNow(setup,db);
        var balance = (await service.ListAsync("sub-operator","marketplace")).Items.Single(i=>i.Actions.Contains("absorb"));
        var proposal = new AdminChange(balance.Id,balance.Revision,"Verified refused reversal against closure case",Guid.NewGuid());
        (await service.SendAsync("sub-operator","marketplace.absorb",proposal)).EnsureSuccessStatusCode();
        var row = (await service.ListAsync("sub-finance","marketplace")).Items.Single(i=>i.Actions.Contains("approve"));
        var approval = new AdminChange(row.Id,row.Revision,"Confirmed unrecoverable",Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden,(await service.SendAsync("sub-operator","marketplace.approve",approval)).StatusCode);
        (await service.SendAsync("sub-finance","marketplace.approve",approval)).EnsureSuccessStatusCode();
        (await service.SendAsync("sub-finance","marketplace.approve",approval)).EnsureSuccessStatusCode();
        await Balanced(db,1712,-1712);
        Assert.Equal(1,await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='absorb-loss'"));
        stub.DisputeStatus = "won";
        await Changed(setup);
        await SettleNow(setup,db);
        await Balanced(db,1712);
        Assert.Single(stub.Calls,c=>c.Path=="/v1/transfers");
    }
}
