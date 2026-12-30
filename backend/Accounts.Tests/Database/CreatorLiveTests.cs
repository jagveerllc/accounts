using System.Net;
using System.Text;
using System.Text.Json;
using Accounts.Application.Administration;
using Accounts.Application.Commerce;
using Accounts.Application.Email;
using Accounts.Infrastructure.Persistence;
using Accounts.StripeBootstrap;
using Accounts.Tests.TestSupport;
using Jagveer.Platform.Contracts.Accounts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Accounts.Tests.Database;

public partial class PostgresMarketplaceTests
{
    private static async Task<List<(string Account, string Product, AppEmailContent Content)>> Notices(BillingSetup setup) =>
        (await setup.Factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().NotificationEmails.AsNoTracking()
            .Where(e => e.IdempotencyKey!.StartsWith("marketplace")).OrderBy(e => e.Id).ToListAsync()))
        .Select(e => (e.AccountId, e.Product!, JsonSerializer.Deserialize<AppEmailContent>(e.Content!)!)).ToList();

    /// <summary>Nobody else works here, so what the operator does is done.</summary>
    private static async Task Decide(ProviderRequests service, string resource, string action, string query, Dictionary<string, string>? fields = null)
    {
        var row = (await service.ListAsync("sub-operator", resource, query)).Items.Single(i => i.Actions.Contains(action));
        (await service.SendAsync("sub-operator", $"{resource}.{action}",
            new AdminChange(row.Id, row.Revision, "Checked", Guid.NewGuid(), fields))).EnsureSuccessStatusCode();
    }

    [PostgresFact]
    public async Task One_operator_runs_a_live_creator_marketplace_with_sales_tax_from_the_application_to_the_refund()
    {
        var settings = CreatorTest.Settings(alone: true);
        settings["App:Environment"] = "Production";
        settings["App:PublicUrl"] = "https://account.example.com";
        settings["Stripe:ApiKey"] = "rk_live_accounts";
        const string approval = "Administration:LiveMarketplace:";
        settings[approval + "InstallationId"] = "studio";
        settings[approval + "PlatformAccount"] = "acct_platform";
        settings[approval + "ApprovalId"] = "CHG-90";
        foreach (var (action, i) in new[] { "refund", "release", "resolve", "reconcile", "loss" }.Select((a, i) => (a, i)))
            settings[approval + "Actions:" + i] = action;
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub
        {
            ProviderSettings = settings, Live = true, Open = true, Tax = 211, ProcessingFee = 88, Policy = o =>
            {
                o.Live = true;
                o.PublishableKey = "pk_live_studio";
                o.Offers.Clear();
            }
        };
        await using var setup = stub.Start(db);
        setup.LiveEvents = true;
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (seller, buyer, request) = await PayCreator(setup, stub, client);
        Assert.False((await seller.Client.GetJsonAsync(Market)).GetProperty("test").GetBoolean());
        Assert.True((await client.PostJsonAsync(Quote, request, HttpStatusCode.OK)).GetProperty("granted").GetBoolean());

        // Stripe collects what a 1099 needs, so nobody has to ask a creator for a tax number.
        Assert.Equal("true", stub.Calls.Single(c => c.Path == "/v1/accounts/acct_creator/capabilities/tax_reporting_us_1099_misc")
            .Field("requested"));

        var checkout = stub.Calls.Single(c => c is { Path: "/v1/checkout/sessions", Body.Length: > 0 });
        Assert.Equal("txcd_10302000", checkout.Field("line_items[0][price_data][product_data][tax_code]"));
        Assert.Equal("card", checkout.Field("allowed_payment_method_types[0]"));
        Assert.Equal("AYRPORT", checkout.Field("payment_intent_data[statement_descriptor_suffix]"));
        Assert.Equal("reader@example.com", checkout.Field("customer_email"));
        Assert.Equal("reader@example.com", checkout.Field("payment_intent_data[receipt_email]"));

        // The tax is the state's: it raises neither the fee nor what the seller earns.
        Assert.Equal(1, await db.ScalarAsync("""
            SELECT count(*) FROM market_payments WHERE gross=2211 AND tax=211 AND tax_region='US-WA' AND payable=1712
            """));
        var month = (await seller.Client.GetJsonAsync(Market + "/statement")).EnumerateArray().Single();
        Assert.Equal(("US-WA", 1, 2000, 211, 0, 1712), (month.Str("region")!, month.GetProperty("payments").GetInt32(),
            month.GetProperty("net").GetInt32(), month.GetProperty("tax").GetInt32(), month.GetProperty("returned").GetInt32(),
            month.GetProperty("share").GetInt32()));
        Assert.Empty((await buyer.Client.GetJsonAsync(Market + "/statement")).EnumerateArray());

        // The product shows the seller what this title earned: totals, for the period and altogether.
        var ask = new CommerceSalesRequest("ayrport", request.Resource, seller.Sub, await seller.PersonalIdAsync(), 7);
        async Task Sold(int count, int returned, int share, int recent)
        {
            var sales = (await client.PostJsonAsync("/v1/commerce/sales", ask, HttpStatusCode.OK)).GetProperty("sales").EnumerateArray().Single();
            Assert.Equal(("sale", "usd"), (sales.Str("kind"), sales.Str("currency")));
            Assert.Equal($$"""{"net":{{count * 2000}},"count":{{count}},"share":{{share}},"returned":{{returned}}}""",
                sales.GetProperty("allTime").GetRawText());
            Assert.Equal(recent, sales.GetProperty("period").GetProperty("count").GetInt32());
        }
        await Sold(1, 0, 1712, 1);
        await db.ScalarAsync("UPDATE market_payments SET paid_at=paid_at-interval '7 days'");
        await Sold(1, 0, 1712, 0);
        await db.ScalarAsync("UPDATE market_payments SET paid_at=paid_at+interval '7 days'");
        Assert.Empty((await client.PostJsonAsync("/v1/commerce/sales", ask with { Resource = "title-other" }, HttpStatusCode.OK))
            .GetProperty("sales").EnumerateArray());
        await client.PostJsonAsync("/v1/commerce/sales", ask with { AccountSub = buyer.Sub }, HttpStatusCode.Forbidden);
        await client.PostJsonAsync("/v1/commerce/sales", ask with { Product = "chaox" }, HttpStatusCode.Forbidden);
        await client.PostJsonAsync("/v1/commerce/sales", ask with { Days = 0 }, HttpStatusCode.BadRequest);
        await seller.Client.PostJsonAsync("/v1/commerce/sales", ask, HttpStatusCode.Unauthorized);

        await buyer.Client.PostJsonAsync($"{Market}/orders/{stub.Order}/refund-request", null, HttpStatusCode.Accepted);
        var service = new ProviderRequests(setup.Factory);
        // The tool writes the same manifest without a running service, for the digest that Administration trusts.
        Assert.Equal(Encoding.UTF8.GetString(CatalogReviewCli.Manifest("accounts",
            "creators,one-operator,marketplace-live:studio:acct_platform:CHG-90:refund+release+resolve+reconcile+loss")), await service.ManifestAsync("sub-operator"));
        await Decide(service, "marketplace", "refund", "ch_story");
        Assert.Equal("2211", stub.Calls.Single(c => c is { Path: "/v1/refunds", Body.Length: > 0 }).Field("amount"));
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE refunded=2211 AND payable=0 AND NOT entitled"));
        Assert.False((await client.PostJsonAsync(Quote, request, HttpStatusCode.OK)).GetProperty("granted").GetBoolean());
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_support_cases"));
        Assert.Empty((await service.ListAsync("sub-operator", "marketplace", view: "records")).Items);
        Assert.Equal(2211, (await seller.Client.GetJsonAsync(Market + "/statement")).EnumerateArray().Single().GetProperty("returned").GetInt32());
        await Sold(1, 1, 0, 1);

        var (sellerId, buyerId) = (await seller.AccountIdAsync(), await buyer.AccountIdAsync());
        var told = await Notices(setup);
        Assert.Equal(
        [
            (sellerId, "accounts", "You can sell your work"),
            (sellerId, "ayrport", "“A winter tale” is approved for sale"),
            (buyerId, "ayrport", "Your payment for “A winter tale” is refunded")
        ], told.Select(t => (t.Account, t.Product, t.Content.Subject)));
        Assert.Equal("https://account.example.com/marketplace?order=" + stub.Order.ToString("N"), told[2].Content.Action!.Url);
    }

    [PostgresFact]
    public async Task Operators_get_one_email_a_day_about_waiting_work_and_another_soon_after_a_question()
    {
        var settings = CreatorTest.Settings(alone: true);
        settings["Marketplace:TaxTasks:0:Id"] = "wa-sales-tax";
        settings["Marketplace:TaxTasks:0:Label"] = "Washington sales tax";
        settings["Marketplace:TaxTasks:0:Region"] = "US-WA";
        settings["Marketplace:TaxTasks:0:From"] = "2026-10-01";
        settings["Marketplace:TaxTasks:0:DueDays"] = "25";
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = settings, Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var worker = new TestUser(setup.Factory, "operator");
        await worker.MeAsync();
        Assert.Equal(0, await setup.RunAsync(new RemindOperatorsCommand()));
        var applicant = new TestUser(setup.Factory, "Second");
        await applicant.Client.PostJsonAsync(Market + "/apply", CreatorTest.Application(), HttpStatusCode.OK);
        Assert.Equal(1, await setup.RunAsync(new RemindOperatorsCommand()));
        Assert.Equal(0, await setup.RunAsync(new RemindOperatorsCommand()));

        var (_, buyer, _) = await PayCreator(setup, stub, client);
        setup.Factory.Time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, await setup.RunAsync(new RemindOperatorsCommand()));
        await buyer.Client.PostJsonAsync($"{Market}/orders/{stub.Order}/support",
            new { reason = "delivery", message = "It stopped opening.", revision = 0 }, HttpStatusCode.Accepted);
        Assert.Equal(1, await setup.RunAsync(new RemindOperatorsCommand()));

        // October is over, and its return was due on 25 November.
        setup.Factory.Time.Advance(TimeSpan.FromDays(50));
        Assert.Equal(1, await setup.RunAsync(new RemindOperatorsCommand()));
        var id = await worker.AccountIdAsync();
        var told = (await Notices(setup)).Where(n => n.Account == id).Select(n => n.Content.Items!.Select(i => i.Title).ToArray()).ToList();
        Assert.Equal(["1 seller application"], told[0]);
        Assert.Equal(["1 payment to decide or answer", "1 seller application"], told[1]);
        Assert.Equal(["1 payment to decide or answer", "1 seller application", "Washington sales tax, October 2026"], told[2]);
    }

    [PostgresFact]
    public async Task Tax_tasks_show_each_period_with_its_figures_until_the_operator_records_the_filing()
    {
        var settings = CreatorTest.Settings(alone: true);
        settings["Marketplace:TaxTasks:0:Id"] = "wa-sales-tax";
        settings["Marketplace:TaxTasks:0:Label"] = "Washington sales tax";
        settings["Marketplace:TaxTasks:0:Region"] = "US-WA";
        settings["Marketplace:TaxTasks:0:From"] = "2026-11-01";
        settings["Marketplace:TaxTasks:0:DueDays"] = "25";
        settings["Marketplace:TaxTasks:1:Id"] = "1099";
        settings["Marketplace:TaxTasks:1:Label"] = "1099 forms for creators";
        settings["Marketplace:TaxTasks:1:From"] = "2026-01-01";
        settings["Marketplace:TaxTasks:1:Months"] = "12";
        settings["Marketplace:TaxTasks:1:DueDays"] = "22";
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = settings, Open = true, Tax = 211 };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        await PayCreator(setup, stub, client);
        await db.ScalarAsync("UPDATE market_payments SET paid_at='2026-12-05T00:00:00Z'");
        setup.Factory.Time.SetUtcNow(new DateTimeOffset(2027, 1, 10, 9, 0, 0, TimeSpan.Zero));
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        async Task<List<AdminItem>> Rows() => (await service.ListAsync("sub-operator", "taxes")).Items.ToList();
        var rows = await Rows();
        Assert.Equal(
        [
            ("wa-sales-tax-2026-11", "Overdue", true), ("1099-2026-01", "To file", true), ("wa-sales-tax-2026-12", "To file", true),
            ("wa-sales-tax-2027-01", "Not over yet", false), ("1099-2027-01", "Not over yet", false)
        ], rows.Select(r => (r.Id, r.Values["state"], r.Actions.Contains("done"))));
        var december = rows.Single(r => r.Id == "wa-sales-tax-2026-12");
        Assert.Equal("Washington sales tax, December 2026", december.Values["target"]);
        Assert.Equal("2027-01-25", december.Values["due"]);
        Assert.StartsWith("Creators' sales in US-WA: 1, $20.00 before tax, $2.11 tax collected", december.Values["details"]);
        Assert.Contains("1 creators sold something", rows.Single(r => r.Id == "1099-2026-01").Values["details"]);

        var early = rows.Single(r => r.Id == "1099-2027-01");
        Assert.Equal(HttpStatusCode.Conflict, (await service.SendAsync("sub-operator", "taxes.done",
            new AdminChange(early.Id, early.Revision, "Too early", Guid.NewGuid(), new() { ["reference"] = "x" }))).StatusCode);
        await Decide(service, "taxes", "done", december.Id, new() { ["reference"] = "WA-4711" });
        var filed = (await Rows()).Single(r => r.Id == december.Id);
        Assert.Equal("Filed", filed.Values["state"]);
        Assert.EndsWith("Filed: WA-4711", filed.Values["details"]);
        Assert.Equal("Record as filed", filed.Values["operation"]);
        Assert.NotEmpty(filed.Values["actor"]);
        // It is in one place.
        Assert.Equal(filed.Id, Assert.Single((await service.ListAsync("sub-operator", "taxes", view: "filed")).Items).Id);
        Assert.Empty(filed.Actions);
    }
}
