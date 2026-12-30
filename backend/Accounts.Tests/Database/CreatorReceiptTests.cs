using System.Net;
using System.Text.Json;
using Accounts.Tests.TestSupport;
using Xunit;

namespace Accounts.Tests.Database;

public partial class PostgresMarketplaceTests
{
    [PostgresFact]
    public async Task Creator_receipt_closes_refund_action_after_full_chargeback_without_a_request()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (seller, buyer, _) = await PayCreator(setup, stub, client);
        async Task<JsonElement> Receipt() =>
            (await buyer.Client.GetJsonAsync(Market + "/purchases")).EnumerateArray().Single();
        Assert.Equal("available", (await Receipt()).Str("refund_status"));
        stub.DisputeStatus = "lost";
        await Changed(setup);
        var receipt = await Receipt();
        Assert.Equal("chargeback", receipt.Str("refund_status"));
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("refund_requested_at").ValueKind);
        Assert.False(receipt.TryGetProperty("disputed", out _));
        await buyer.Client.PostJsonAsync($"{Market}/orders/{stub.Order}/refund-request", null, HttpStatusCode.NotFound);
        var statement = (await seller.Client.GetJsonAsync(Market)).GetProperty("sales").EnumerateArray().Single();
        Assert.Equal(JsonValueKind.Null, statement.GetProperty("refund_status").ValueKind);
        Assert.Equal(JsonValueKind.Null, statement.GetProperty("refund_guaranteed").ValueKind);
    }
}
