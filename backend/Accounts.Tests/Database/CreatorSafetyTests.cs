using System.Net;
using Accounts.Application.Administration;
using Accounts.Application.Billing;
using Accounts.Application.Commerce;
using Accounts.Infrastructure.Commerce;
using Accounts.Infrastructure.Stripe;
using Accounts.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Database;

/// <summary>What keeps a creator's money right when something goes wrong: a doubtful seller, an empty balance, no answer.</summary>
public partial class PostgresMarketplaceTests
{
    private static Dictionary<string, string?> LiveSettings()
    {
        var settings = CreatorTest.Settings(alone: true);
        settings["App:Environment"] = "Production";
        settings["App:PublicUrl"] = "https://account.example.com";
        settings["Stripe:ApiKey"] = "rk_live_accounts";
        const string approval = "Administration:LiveMarketplace:";
        settings[approval + "InstallationId"] = "studio";
        settings[approval + "PlatformAccount"] = "acct_platform";
        settings[approval + "ApprovalId"] = "CHG-90";
        foreach (var (action, i) in new[] { "refund", "release", "resolve", "reconcile" }.Select((a, i) => (a, i)))
            settings[approval + "Actions:" + i] = action;
        return settings;
    }

    private static Task Reserve(BillingSetup setup) => setup.Factory.WithScopeAsync(async sp =>
    {
        await sp.GetRequiredService<MarketStore>().ReserveShares(sp.GetRequiredService<MarketplaceStripe>(), CancellationToken.None);
        return true;
    });

    [PostgresFact]
    public async Task Creator_settlement_waits_while_the_operator_holds_a_sellers_payouts()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), ProcessingFee = 88, Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (seller, _, request) = await PayCreator(setup, stub, client);
        var account = await seller.AccountIdAsync();
        await CreatorTest.Review(setup, "withhold", account, "We are looking into a report about your work.", "balances");
        await db.ScalarAsync("UPDATE market_payments SET payout_qualified_at=now()");
        await SettleNow(setup, db);
        Assert.DoesNotContain(stub.Calls, c => c.Path == "/v1/transfers");
        Assert.Equal("suspended", (await seller.Client.GetJsonAsync(Market)).Str("payoutStatus"));
        Assert.Empty((await client.PostJsonAsync(Quote, request with { AccountSub = null }, HttpStatusCode.OK)).GetProperty("offers").EnumerateArray());
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        var row = Assert.Single((await service.ListAsync("sub-operator", "balances")).Items, i => i.Actions.Contains("payout"));
        Assert.Equal("On hold", row.Values["state"]);
        Assert.EndsWith("USD 1712 cents not sent yet", row.Values["details"]);

        await CreatorTest.Review(setup, "payout", account, resource: "balances");
        await SettleNow(setup, db);
        await Balanced(db, 1712);
        var told = (await Notices(setup)).Where(n => n.Account == account).Select(n => n.Content.Subject).ToList();
        Assert.Contains("Your payouts are on hold", told);
        Assert.Equal("Your payouts continue", told[^1]);
    }

    [PostgresFact]
    public async Task Creator_settlement_tries_again_by_itself_when_the_operators_balance_is_too_low()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(alone: true), ProcessingFee = 88, Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        await PayCreator(setup, stub, client);
        await db.ScalarAsync("UPDATE market_payments SET payout_qualified_at=now()");
        stub.RefuseMoney = "balance_insufficient";
        await SettleNow(setup, db);
        Assert.Equal(1, await db.ScalarAsync("""
            SELECT count(*) FROM market_payments WHERE balance_short AND NOT review AND hold IS NULL
              AND retry_at BETWEEN now()+interval '2 hours' AND now()+interval '4 hours'
            """));
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_moves"));
        await setup.RunAsync(new RemindOperatorsCommand());
        Assert.Contains("1 creator’s share couldn’t be sent",
            (await Notices(setup)).SelectMany(n => n.Content.Items ?? []).Select(i => i.Title));

        stub.RefuseMoney = null;
        await SettleNow(setup, db);
        await Balanced(db, 1712);
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE balance_short"));
        Assert.Equal(2, stub.Calls.Where(c => c.Path == "/v1/transfers").Select(c => c.Key).Distinct().Count());
    }

    [PostgresFact]
    public async Task Creator_settlement_takes_a_refused_debt_back_after_the_sellers_next_share()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), ProcessingFee = 88, Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        await PayCreator(setup, stub, client);
        await db.ScalarAsync("UPDATE market_payments SET payout_qualified_at=now()");
        await SettleNow(setup, db);
        stub.Refunded = 2000;
        await Changed(setup);
        stub.RefuseMoney = "balance_insufficient";
        await SettleNow(setup, db);
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE review AND hold='refused' AND transferred=1712 AND payable=0"));
        stub.RefuseMoney = null;

        // Small sales: together they pass the payout minimum, but don't cover the debt yet. So nothing is sent.
        async Task Sell(string charge, long share) => await db.ScalarAsync($"""
            INSERT INTO market_payments(charge,order_id,currency,gross,tax,refunded,disputed,payable,paid_at,release_at,review,entitled,retry_at)
              SELECT '{charge}',order_id,currency,gross,tax,0,0,{share},paid_at,release_at,false,entitled,now()+interval '1 day'
              FROM market_payments WHERE charge='ch_story'
            """);
        const string sending = "SELECT count(*) FROM market_payments WHERE charge LIKE 'ch_next%' AND payout_qualified_at IS NOT NULL";
        await db.ScalarAsync("""UPDATE market_orders SET terms=jsonb_set(terms,'{creator,policy,payoutCents}','500')""");
        await Sell("ch_next1", 900);
        await Sell("ch_next2", 811);
        await Settle(setup);
        Assert.Equal(0, await db.ScalarAsync(sending));
        await Sell("ch_next3", 1);
        await Settle(setup);
        Assert.Equal(3, await db.ScalarAsync(sending));

        // Each share alone is smaller than the debt. It is taken back once all of them have arrived.
        foreach (var (charge, share, retried) in new[] { ("ch_next1", 900, 0), ("ch_next2", 811, 0), ("ch_next3", 1, 1) })
        {
            await db.ScalarAsync($"""
                INSERT INTO market_moves(id,charge,provider_id,amount,retry_at,currency,settlement,from_balance)
                VALUES(gen_random_uuid(),'{charge}','tr_{charge}',{share},now(),'usd',{share},false)
                """);
            await setup.Factory.WithScopeAsync(async sp => await sp.GetRequiredService<MarketStore>().RetryRecoveries(charge, CancellationToken.None));
            Assert.Equal(retried, await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='retry-recovery' AND reference='ch_story'"));
        }
        Assert.True(await Settle(setup));
        Assert.Equal(0, await db.ScalarAsync("SELECT transferred FROM market_payments WHERE charge='ch_story' AND NOT review"));
        Assert.Equal("1712", stub.Calls.Last(c => c.Path == "/v1/transfers/tr_story/reversals").Field("amount"));
    }

    [PostgresFact]
    public async Task Creator_settlement_waits_when_the_buyers_address_is_in_another_country()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), ProcessingFee = 88, Open = true, BuyerCountry = "CA" };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        await PayCreator(setup, stub, client);
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE review AND hold='country'"));
        await SettleNow(setup, db, expected: false);
        Assert.DoesNotContain(stub.Calls, c => c.Path == "/v1/transfers");
        // Without automatic tax, Stripe asks for the address only because we say so.
        Assert.Equal("required", stub.Calls.Single(c => c.Path == "/v1/checkout/sessions" && c.Body.Length > 0).Field("billing_address_collection"));
    }

    [PostgresFact]
    public async Task Creators_shares_stay_in_the_operators_Stripe_balance_until_they_are_sent()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub
        {
            ProviderSettings = CreatorTest.Settings(), ProcessingFee = 88, Tax = 211, Open = true, Policy = o => o.ReserveShares = true
        };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        MarketplaceStub.Call[] Kept() => stub.Calls.Where(c => c.Path == "/v1/balance_settings").ToArray();
        Task Later() => db.ScalarAsync("UPDATE market_reserve SET retry_at=now()");
        const string field = "payments[payouts][minimum_balance_by_currency][usd]";
        await Reserve(setup);
        Assert.Empty(Kept());
        await PayCreator(setup, stub, client);
        await Reserve(setup);
        Assert.Empty(Kept());
        await Later();
        await Reserve(setup);
        // Everything that is left of the payment, the state's tax included.
        Assert.Equal((2211 - 88).ToString(), Assert.Single(Kept()).Field(field));
        await Later();
        await Reserve(setup);
        Assert.Single(Kept());
        await db.ScalarAsync("UPDATE market_reserve SET retry_at=now(),set_at=now()-interval '25 hours'");
        await Reserve(setup);
        Assert.Equal(2, Kept().Length);

        await db.ScalarAsync("UPDATE market_payments SET payout_qualified_at=now()");
        await SettleNow(setup, db);
        await Later();
        await Reserve(setup);
        Assert.Equal(3, Kept().Length);
        Assert.Contains("usd%5D=", Kept()[^1].Body);
        Assert.Equal("", Kept()[^1].Field(field));
        Assert.Equal(3, Kept().Select(c => c.Key).Distinct().Count());
    }

    [PostgresFact]
    public async Task Creator_enrollment_keeps_one_Stripe_account_when_the_request_for_its_tax_form_fails()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings() };
        await using var setup = stub.Start(db);
        var seller = new TestUser(setup.Factory, "Applicant");
        await seller.Client.PostJsonAsync(Market + "/apply", CreatorTest.Application(), HttpStatusCode.OK);
        await CreatorTest.Review(setup, "admit", await seller.AccountIdAsync());
        stub.BeforeResponse = call => call.Path.EndsWith("tax_reporting_us_1099_misc", StringComparison.Ordinal)
            ? throw new HttpRequestException("Simulated outage") : Task.CompletedTask;
        Assert.False((await seller.Client.PostAsync(Market + "/enroll",
            System.Net.Http.Json.JsonContent.Create(new { country = "US" }))).IsSuccessStatusCode);
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_sellers WHERE stripe_id='acct_creator' AND NOT tax_form"));
        stub.BeforeResponse = null;
        for (var i = 0; i < 2; i++)
            await seller.Client.PostJsonAsync(Market + "/enroll", new { country = "US" }, HttpStatusCode.OK);
        Assert.Single(stub.Calls, c => c is { Path: "/v2/core/accounts", Body.Length: > 0 });
        Assert.Equal(2, stub.Calls.Count(c => c.Path.EndsWith("tax_reporting_us_1099_misc", StringComparison.Ordinal)));
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_sellers WHERE tax_form"));
    }

    [PostgresFact]
    public async Task A_live_refund_that_Stripe_refused_or_never_answered_can_be_decided_again()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub
        {
            ProviderSettings = LiveSettings(), Live = true, Open = true, ProcessingFee = 88, Policy = o =>
            {
                o.Live = true;
                o.PublishableKey = "pk_live_studio";
                o.Offers.Clear();
            }
        };
        await using var setup = stub.Start(db);
        setup.LiveEvents = true;
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (_, buyer, _) = await PayCreator(setup, stub, client);
        await buyer.Client.PostJsonAsync($"{Market}/orders/{stub.Order}/refund-request", null, HttpStatusCode.Accepted);
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        async Task<AdminItem[]> Rows() => (await service.ListAsync("sub-operator", "marketplace", "ch_story")).Items.ToArray();
        async Task<HttpResponseMessage> Refund()
        {
            var row = (await Rows()).Single(i => i.Actions.Contains("refund"));
            (await service.SendAsync("sub-operator", "marketplace.refund",
                new AdminChange(row.Id, row.Revision, "Within the window", Guid.NewGuid()))).EnsureSuccessStatusCode();
            var review = (await Rows()).Single(i => i.Actions.Contains("approve"));
            return await service.SendAsync("sub-operator", "marketplace.approve",
                new AdminChange(review.Id, review.Revision, "Checked", Guid.NewGuid()));
        }

        // Refused: nothing happened, so it can be decided again at once.
        stub.RefuseMoney = "charge_disputed";
        Assert.Equal(HttpStatusCode.Conflict, (await Refund()).StatusCode);
        stub.RefuseMoney = null;
        Assert.Contains(await Rows(), i => i.Actions.Contains("refund"));

        // No answer: Stripe may have made it. The item waits, and the same refund goes out with the same key.
        stub.BeforeResponse = call => call is { Path: "/v1/refunds", Body.Length: > 0 }
            ? throw new HttpRequestException("Simulated outage") : Task.CompletedTask;
        Assert.False((await Refund()).IsSuccessStatusCode);
        stub.BeforeResponse = null;
        Assert.DoesNotContain(await Rows(), i => i.Actions.Contains("approve"));
        setup.Factory.Time.Advance(TimeSpan.FromMinutes(16));
        (await Refund()).EnsureSuccessStatusCode();
        var sent = stub.Calls.Where(c => c is { Path: "/v1/refunds", Body.Length: > 0 }).ToArray();
        Assert.Equal(sent[^2].Key, sent[^1].Key);
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE refunded=2000 AND payable=0 AND NOT entitled"));
    }

    [PostgresFact]
    public async Task A_buyer_who_asks_again_after_the_answer_is_told_so_and_a_deleted_buyers_words_are_erased()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (_, buyer, _) = await PayCreator(setup, stub, client);
        // After the refund window an operator may decline.
        await db.ScalarAsync("UPDATE market_payments SET paid_at=now()-interval '15 days'");
        var path = $"{Market}/orders/{stub.Order}";
        await buyer.Client.PostJsonAsync(path + "/refund-request", null, HttpStatusCode.Accepted);
        var support = (await buyer.Client.GetJsonAsync(Market + "/library")).EnumerateArray().Single().GetProperty("support");
        await buyer.Client.PostJsonAsync(path + "/support", new
        {
            reason = "details", message = "My address is 1 Private Lane.", revision = support.GetProperty("revision").GetInt32()
        }, HttpStatusCode.Accepted);
        Assert.True(await setup.Factory.WithScopeAsync(sp => sp.GetRequiredService<MarketStore>()
            .ResolveRefund("operator", "ch_story", "Outside the window", CancellationToken.None)));
        Assert.Equal("refund-decided", (await buyer.Client.PostJsonAsync(path + "/refund-request", null, HttpStatusCode.Conflict)).Code());
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='refund-request'"));

        const string words = "SELECT count(*) FROM (SELECT message FROM market_support_cases UNION ALL SELECT message FROM market_support_history) m WHERE message LIKE '%Private%'";
        Assert.True(await db.ScalarAsync(words) > 0);
        await buyer.Client.PostJsonAsync("/api/account/delete", new { confirmation = buyer.Email }, HttpStatusCode.NoContent);
        Assert.Equal(0, await db.ScalarAsync(words));
    }

    [PostgresFact]
    public async Task CreatorListing_another_owner_of_the_workspace_can_pause_and_update_but_not_price_or_publish()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var seller = new TestUser(setup.Factory, "Applicant");
        await CreatorTest.Enroll(setup, seller);
        var team = (await seller.CreateTeamAsync("Publishers")).Str("id");
        var live = await PublishWork(setup, client, Work(team, seller.Sub));
        var (partner, member) = (new TestUser(setup.Factory, "Partner"), new TestUser(setup.Factory, "Member"));
        await seller.AddMemberAsync(team, partner, "owner");
        await seller.AddMemberAsync(team, member, "admin");
        var theirs = live with { AccountSub = partner.Sub };

        var seen = await client.PostJsonAsync(Listings + "/status", theirs, HttpStatusCode.OK);
        Assert.True(seen.GetProperty("shared").GetBoolean());
        Assert.False((await client.PostJsonAsync(Listings + "/status", live, HttpStatusCode.OK)).GetProperty("shared").GetBoolean());
        var update = theirs with { Action = "submit", Version = Guid.NewGuid().ToString(), Amount = 2000 };
        await client.PostJsonAsync(Listings, update with { Amount = 2500 }, HttpStatusCode.Forbidden);
        await client.PostJsonAsync(Listings, update with { AccountSub = member.Sub }, HttpStatusCode.Forbidden);
        var submitted = await client.PostJsonAsync(Listings, update, HttpStatusCode.OK);
        Assert.Equal("pending", submitted.Str("state"));
        Assert.Equal(1, await db.ScalarAsync($"SELECT count(DISTINCT owner_id) FROM market_listings WHERE owner_id='{await seller.AccountIdAsync()}'"));
        await CreatorTest.Review(setup, "accept", live.Resource);
        var approved = (await client.PostJsonAsync(Listings + "/status", update, HttpStatusCode.OK)).GetProperty("revision").GetInt32();
        var publish = update with { Action = "publish", Revision = approved, Amount = null };
        Assert.Equal("invalid-seller", (await client.PostJsonAsync(Listings, publish, HttpStatusCode.Forbidden)).Code());
        var published = await client.PostJsonAsync(Listings, publish with { AccountSub = seller.Sub }, HttpStatusCode.OK);
        var paused = await client.PostJsonAsync(Listings,
            publish with { Action = "pause", Revision = published.GetProperty("revision").GetInt32() }, HttpStatusCode.OK);
        Assert.Equal("paused", paused.Str("state"));
    }

    [PostgresFact]
    public async Task CreatorListing_a_seller_sees_the_price_of_their_own_title_and_gets_no_quote()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings() };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var seller = new TestUser(setup.Factory, "Applicant");
        await CreatorTest.Enroll(setup, seller);
        var live = await PublishWork(setup, client, Work(await seller.PersonalIdAsync(), seller.Sub));
        var own = await client.PostJsonAsync(Quote, new QuoteRequest(live.Product, live.Resource, live.Version, seller.Sub), HttpStatusCode.OK);
        Assert.True(own.GetProperty("own").GetBoolean());
        Assert.Equal(2000, own.GetProperty("offers").EnumerateArray().Single().GetProperty("amount").GetInt32());
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_quotes"));
    }
}
