using System.Net;
using Accounts.Application.Administration;
using Accounts.Application.Billing;
using Accounts.Application.Commerce;
using Accounts.Api.Startup;
using Accounts.Application.Catalog;
using Accounts.Infrastructure.Commerce;
using Accounts.Infrastructure.Persistence;
using Accounts.Infrastructure.Stripe;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Accounts.Tests.Database;

/// <summary>Real authentication, migrations, signed events and journal. Only provider I/O is simulated.</summary>
public partial class PostgresMarketplaceTests
{
    private const string Market = "/api/marketplace";
    private const string Access = "/v1/commerce/access";

    // What a row of the operators' payments is. The page itself doesn't say it.
    private static string Kind(AdminItem item) =>
        item.Values["operation"] != "" ? "request" : item.Values["amount"] != "" ? "payment" : "event";

    private static async Task<TestUser> Purchase(BillingSetup setup, MarketplaceStub stub)
    {
        var creator = new TestUser(setup.Factory, "Creator");
        await creator.Client.PostJsonAsync(Market + "/enroll", new { country = stub.SellerCountry }, HttpStatusCode.OK);
        var buyer = new TestUser(setup.Factory, "Buyer");
        await buyer.MeAsync();
        (await Granted(setup, buyer.Sub)).Should().BeFalse();
        var body = new { offer = "story", revision = 2, attempt = stub.Order };
        var response = await buyer.Client.PostJsonAsync(Market + "/checkout", body, HttpStatusCode.OK);
        response.Str("url").Should().Be("https://checkout.stripe.com/c/pay/cs_story");
        return buyer;
    }

    [PostgresFact]
    public async Task A_direct_operator_sale_rechecks_delivery_even_when_resuming_an_existing_checkout()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { CanDeliver = false, Open = true };
        await using var setup = stub.Start(db);
        var seller = new TestUser(setup.Factory, "Creator");
        await seller.Client.PostJsonAsync(Market + "/enroll", new { country = "US" }, HttpStatusCode.OK);
        var buyer = new TestUser(setup.Factory, "Buyer");
        await buyer.MeAsync();
        (await Granted(setup, buyer.Sub)).Should().BeFalse(); // Cached quote from before withdrawal.
        var body = new { offer = "story", revision = 2, attempt = stub.Order };
        var refused = await buyer.Client.PostJsonAsync(Market + "/checkout", body, HttpStatusCode.Conflict);
        refused.Code().Should().Be("product-check-failed");
        stub.Calls.Should().NotContain(c => c.Path == "/v1/checkout/sessions");
        stub.DeliveryRequests.Single().Should().Be(("sale", "story_one", "operator-v1", buyer.Sub));

        stub.CanDeliver = true;
        await buyer.Client.PostJsonAsync(Market + "/checkout", body, HttpStatusCode.OK);
        stub.CanDeliver = false;
        await buyer.Client.PostJsonAsync(Market + "/checkout", body, HttpStatusCode.Conflict);
        stub.DeliveryRequests.Should().HaveCount(3);
        stub.Calls.Count(c => c.Path == "/v1/checkout/sessions").Should().Be(1);
    }

    private static Task<bool> Process(BillingSetup setup) =>
        setup.Factory.WithScopeAsync<bool>(sp => sp.GetRequiredService<MarketStore>()
            .ProcessAsync(sp.GetRequiredService<MarketplaceStripe>(), CancellationToken.None));

    private static Task<bool> Settle(BillingSetup setup) =>
        setup.Factory.WithScopeAsync<bool>(sp => sp.GetRequiredService<MarketStore>()
            .SettleAsync(sp.GetRequiredService<MarketplaceStripe>(), CancellationToken.None));

    private static async Task<bool> Granted(BillingSetup setup, string subject = "sub-buyer")
    {
        using var service = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var result = await service.ExchangeAsync("access", [("lab-east", "ayrport"), ("studio", "story_one"), ("example-user", subject)]);
        return result.GetProperty("granted").GetBoolean();
    }

    private static async Task Pay(BillingSetup setup, MarketplaceStub stub)
    {
        var session = new { id = "cs_story", @object = "checkout.session", metadata = stub.Metadata };
        for (var i = 0; i < 2; i++)
            (await setup.SendEventAsync("checkout.session.completed", session, "evt_sale")).Should().Be("marketplace");
        (await Process(setup)).Should().BeTrue();
        (await Process(setup)).Should().BeFalse();
    }

    [PostgresFact]
    public async Task Enrollment_and_embedded_seller_sessions_require_a_recent_sign_in_and_the_same_creator()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        var creator = new TestUser(setup.Factory, "Creator");
        using var stale = creator.SignedInAt(setup.Factory.Time.GetUtcNow().AddHours(-1));
        await stale.PostJsonAsync(Market + "/enroll", new { country = "US" }, HttpStatusCode.Forbidden);
        var applicant = new TestUser(setup.Factory, "Applicant");
        await applicant.Client.PostJsonAsync(Market + "/enroll",new { country = "US" },HttpStatusCode.Forbidden);
        (await applicant.Client.GetJsonAsync(Market)).GetProperty("countries").GetArrayLength().Should().Be(0);
        stub.Calls.Should().BeEmpty();

        for (var i = 0; i < 2; i++)
            await creator.Client.PostJsonAsync(Market + "/enroll", new { country = "US" }, HttpStatusCode.OK);
        stub.Calls.Count(c => c.Path == "/v2/core/accounts").Should().Be(1);
        (await db.ScalarAsync("SELECT count(*) FROM market_sellers")).Should().Be(1);

        var other = new TestUser(setup.Factory, "Other");
        await other.Client.PostJsonAsync(Market + "/session", null, HttpStatusCode.Forbidden);
        await stale.PostJsonAsync(Market + "/session", null, HttpStatusCode.Forbidden);
        await other.Client.GetJsonAsync(Market + "/operator", HttpStatusCode.Forbidden);
        var session = await creator.Client.PostJsonAsync(Market + "/session", null, HttpStatusCode.OK);
        session.Str("clientSecret").Should().Be("test_session");
        stub.Calls.Single(c => c.Path == "/v1/account_sessions").Field("account").Should().Be("acct_creator");
        var dashboard = await creator.Client.PostJsonAsync(Market + "/dashboard", null, HttpStatusCode.OK);
        dashboard.Str("url").Should().Be("https://connect.stripe.com/express/test");
        var payouts = await creator.Client.GetJsonAsync(Market + "/payouts");
        payouts[0].Str("status").Should().Be("paid");
        stub.Calls.Single(c => c.Path == "/v1/payouts").Account.Should().Be("acct_creator");
        (await db.ScalarAsync("""
            SELECT count(*) FROM market_payouts
            WHERE provider_id='po_demo' AND status='paid' AND amount=100 AND currency='usd'
            """)).Should().Be(1);
        var self = await creator.Client.PostJsonAsync(Market + "/checkout",
            new { offer = "story", revision = 2, attempt = Guid.NewGuid() }, HttpStatusCode.Forbidden);
        self.Code().Should().Be("invalid-seller");
        stub.Calls.Should().NotContain(c => c.Path == "/v1/checkout/sessions");
    }

    [PostgresFact]
    public async Task A_new_attempt_by_the_same_buyer_resumes_the_verified_open_checkout()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { Open = true };
        await using var setup = stub.Start(db);
        var buyer = await Purchase(setup, stub);
        var next = await buyer.Client.PostJsonAsync(Market + "/checkout",
            new { offer = "story", revision = 2, attempt = Guid.NewGuid() }, HttpStatusCode.OK);
        next.Str("url").Should().Be("https://checkout.stripe.com/c/pay/cs_story");
        stub.Calls.Count(c => c.Path == "/v1/checkout/sessions").Should().Be(1);
        stub.Calls.Should().Contain(c => c.Path == "/v1/checkout/sessions/cs_story");
        (await db.ScalarAsync("SELECT count(*) FROM market_orders")).Should().Be(1);
        (await Granted(setup)).Should().BeFalse();
    }

    [PostgresFact]
    public async Task Checkout_needs_a_recent_product_lookup_for_this_exact_subject_and_resource()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        var creator = new TestUser(setup.Factory, "Creator");
        await creator.Client.PostJsonAsync(Market + "/enroll", new { country = "US" }, HttpStatusCode.OK);
        var buyer = new TestUser(setup.Factory, "Buyer");
        var other = new TestUser(setup.Factory, "Other");
        await other.MeAsync();
        var body = new { offer = "story", revision = 2, attempt = stub.Order };
        (await Granted(setup, other.Sub)).Should().BeFalse();
        await buyer.Client.PostJsonAsync(Market + "/checkout", body, HttpStatusCode.Forbidden);
        (await Granted(setup)).Should().BeFalse();
        await db.ScalarAsync("UPDATE market_permits SET expires_at=now()-interval '1 minute'");
        await buyer.Client.PostJsonAsync(Market + "/checkout", body, HttpStatusCode.Forbidden);
        stub.DeliveryRequests.Should().BeEmpty();
        stub.Calls.Should().NotContain(c => c.Path == "/v1/checkout/sessions");
        (await db.ScalarAsync("SELECT count(*) FROM market_orders")).Should().Be(0);
        (await Granted(setup)).Should().BeFalse();
        await buyer.Client.PostJsonAsync(Market + "/checkout", body, HttpStatusCode.OK);
    }

    [PostgresFact]
    public async Task A_product_reads_the_prices_of_what_it_sells_now()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub
        {
            Policy = o =>
            {
                var story = o.Offers["story"];
                o.Offers["yearly"] = story with { Kind = "yearly", Label = "Story, each year", Amount = 1200 };
                o.Offers["monthly"] = story with { Kind = "monthly", Label = "Story, each month", Amount = 150 };
                o.Offers["another"] = story with { Resource = "game_one", Label = "Game", Amount = 500 };
                o.Offers["tip"] = story with { Kind = "tip" };
                o.Offers["retired"] = story with { Enabled = false, Amount = 100 };
                o.Offers["elsewhere"] = story with { Product = "chaox" };
            }
        };
        await using var setup = stub.Start(db);
        using var service = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));

        var answer = await service.ExchangeAsync("offers", [("lab-east", "ayrport")]);

        answer.GetProperty("offers").EnumerateArray()
            .Select(o => (o.Str("resource"), o.Str("label"), o.Str("kind"), o.GetProperty("amount").GetInt64(), o.Str("currency")))
            .Should().Equal(
                ("game_one", "Game", "sale", 500, "usd"),
                ("story_one", "Story", "sale", 2000, "usd"),
                ("story_one", "Story, each month", "monthly", 150, "usd"),
                ("story_one", "Story, each year", "yearly", 1200, "usd"));
        (await service.GetJsonAsync("/v1/commerce/offers?product=chaox", HttpStatusCode.Forbidden)).Code().Should().Be("product-mismatch");
        await new TestUser(setup.Factory, "Buyer").Client.GetJsonAsync("/v1/commerce/offers?product=ayrport", HttpStatusCode.Unauthorized);
        // Asking for prices is no check of a person, so nobody can order because of it.
        (await db.ScalarAsync("SELECT count(*) FROM market_permits")).Should().Be(0);

        using var paused = new MarketplaceStub { Policy = o => o.AcceptOrders = false };
        await using var pausedSetup = paused.Start(db);
        using var asking = pausedSetup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        (await asking.GetJsonAsync("/v1/commerce/offers?product=ayrport")).GetProperty("offers").GetArrayLength().Should().Be(0);
    }

    [PostgresFact]
    public async Task Closing_marketplace_sales_expires_open_sessions_and_honors_paid_racing_renewals_once()
    {
        foreach (var captured in new[] { false, true })
        {
            await using var db = TemporaryDatabase.Create();
            using var stub = new MarketplaceStub { Open = true, Recurring = true };
            await using (var setup = stub.Start(db, Api.InstanceTests.Instances))
                await Purchase(setup, stub);

            using var next = new MarketplaceStub
            {
                Order = stub.Order, Open = !captured, Recurring = true, CancelAtPeriodEnd = false
            };
            await using var closed = next.Start(db, options =>
            {
                Api.InstanceTests.Instances(options);
                options.Products["ayrport"].CommerceState = "closed";
            });
            await closed.Factory.WithScopeAsync(async services =>
            {
                var store = services.GetRequiredService<MarketStore>();
                await store.ScheduleRechecks(default);
                await store.ScheduleRechecks(default);
                return true;
            });
            if (captured)
            {
                var session = new { id = "cs_story", @object = "checkout.session", metadata = next.Metadata };
                for (var i = 0; i < 2; i++)
                    await closed.SendEventAsync("checkout.session.completed", session, "evt_end");
            }
            (await Process(closed)).Should().BeTrue();
            for (var i = 0; i < 4 && await Process(closed); i++) { }
            (await Process(closed)).Should().BeFalse();
            next.Calls.Count(c => c.Path == "/v1/checkout/sessions/cs_story/expire").Should().Be(captured ? 0 : 1);
            next.Calls.Count(c => c.Field("cancel_at_period_end") == "true").Should().Be(captured ? 1 : 0);
            (await Granted(closed)).Should().Be(captured);
            (await db.ScalarAsync("SELECT count(*) FROM market_payments")).Should().Be(captured ? 1 : 0);
        }
    }

    [PostgresFact]
    public async Task A_disabled_market_cannot_abandon_a_purchase_omitted_by_a_legacy_catalog()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        await Purchase(setup, stub);
        await Pay(setup, stub);
        await setup.Factory.WithScopeAsync(async services =>
        {
            var options = services.GetRequiredService<IOptions<CatalogOptions>>().Value;
            options.Products.Remove("ayrport").Should().BeTrue();
            foreach (var item in options.Billing!.Items.Where(p => p.Value.Product == "ayrport").ToArray())
                options.Billing.Items.Remove(item.Key);
            var legacy = new ProductCatalog(options);
            legacy.HasInstanceBindings.Should().BeFalse();
            var guard = ActivatorUtilities.CreateInstance<InstanceBindings>(services, legacy, Options.Create(new MarketplaceOptions()));
            await FluentActions.Invoking(() => guard.StartAsync(default)).Should()
                .ThrowAsync<InvalidOperationException>().WithMessage("*outstanding purchases*");
            return true;
        });
    }

    [PostgresFact]
    public async Task Shutdown_and_retirement_preserve_pending_receipt_and_legacy_refund_requests_after_settlement()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db, Api.InstanceTests.Instances);
        await Purchase(setup, stub);
        await Pay(setup, stub);
        await db.ScalarAsync("""
            UPDATE market_orders SET closed=true;
            UPDATE market_payments SET review=false,pending=false,entitled=false,transferred=payable;
            UPDATE market_inbox SET processed_at=now() WHERE processed_at IS NULL
            """);
        await setup.Factory.WithScopeAsync(async services =>
        {
            var options = services.GetRequiredService<IOptions<CatalogOptions>>().Value;
            var disabled = ActivatorUtilities.CreateInstance<InstanceBindings>(services,
                new ProductCatalog(options), Options.Create(new MarketplaceOptions()));
            options.Products["ayrport"].CommerceState = "retired";
            var retired = ActivatorUtilities.CreateInstance<InstanceBindings>(services, new ProductCatalog(options));
            Task Disable() => disabled.StartAsync(default);
            Task Retire() => retired.StartAsync(default);
            await Disable();
            foreach (var reference in new[] { "ch_story", stub.Order.ToString() })
            {
                await db.ScalarAsync($"""
                    INSERT INTO market_audit(actor,action,reference,created_at)
                    SELECT buyer,'refund-request','{reference}',now()-interval '1 minute' FROM market_orders
                    """);
                await FluentActions.Invoking(Disable).Should().ThrowAsync<InvalidOperationException>().WithMessage("*outstanding purchases*");
                await FluentActions.Invoking(Retire).Should().ThrowAsync<InvalidOperationException>().WithMessage("*outstanding purchases*");
                (await services.GetRequiredService<MarketStore>().ResolveRefund("reviewer", reference, "Verified", default))
                    .Should().BeTrue();
                await Disable();
            }
            await Retire();
            return true;
        });
    }

    [PostgresFact]
    public async Task Exact_resource_access_survives_closure_but_not_suspension_or_cross_instance_replay()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using (var setup = stub.Start(db, Api.InstanceTests.Instances))
        {
            var buyer = await Purchase(setup, stub);
            await Pay(setup, stub);
            (await Granted(setup, buyer.Sub)).Should().BeTrue();
            await setup.Factory.WithScopeAsync(async services =>
            {
                var options = services.GetRequiredService<IOptions<CatalogOptions>>().Value;
                options.Products["ayrport"].CommerceState = "retired";
                var guard = ActivatorUtilities.CreateInstance<InstanceBindings>(services, new ProductCatalog(options));
                await FluentActions.Invoking(() => guard.StartAsync(default)).Should()
                    .ThrowAsync<InvalidOperationException>().WithMessage("*outstanding purchases*");
                return true;
            });
            using var sibling = setup.Factory.ClientFor(TestTokens.Service("poems-service"));
            var request = new { product = "poems", resource = "story_one", accountSub = buyer.Sub };
            (await sibling.PostJsonAsync(Access, request, HttpStatusCode.OK)).GetProperty("granted")
                .GetBoolean().Should().BeFalse();
            await sibling.PostJsonAsync(Access, request with { product = "ayrport" }, HttpStatusCode.Forbidden);
        }
        foreach (var state in new[] { "closed", "suspended", "closed" })
        {
            using var next = new MarketplaceStub();
            await using var setup = next.Start(db, options =>
            {
                Api.InstanceTests.Instances(options);
                options.Products["ayrport"].CommerceState = state;
            });
            await setup.Factory.WithScopeAsync(async services =>
            {
                await services.GetRequiredService<MarketStore>().ScheduleRechecks(default);
                return true;
            });
            (await Granted(setup)).Should().Be(state == "closed");
            var another = new TestUser(setup.Factory, "Another");
            var market = await another.Client.GetJsonAsync(Market);
            market.GetProperty("offers").GetArrayLength().Should().Be(0);
            await another.Client.PostJsonAsync(Market + "/checkout",
                new { offer = "story", revision = 2, attempt = Guid.NewGuid() }, HttpStatusCode.NotFound);
            (await db.ScalarAsync("SELECT count(*) FROM market_permits")).Should().Be(0);
            (await db.ScalarAsync("SELECT count(*) FROM market_orders")).Should().Be(1);
        }
    }

    [PostgresFact]
    public async Task A_bound_database_cannot_be_reused_across_modes_platforms_or_installations()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        await Purchase(setup, stub);
        await Pay(setup, stub);
        await setup.Factory.WithScopeAsync(async services =>
        {
            var database = services.GetRequiredService<IOptions<DatabaseOptions>>();
            foreach (var (name, platform, live) in new[]
            {
                ("studio", "acct_platform", true), ("other", "acct_platform", false), ("studio", "acct_other", false)
            })
            {
                var mismatched = new MarketStore(database, Options.Create(new MarketplaceOptions
                    { InstallationId = name, PlatformAccount = platform, Live = live }), services.GetRequiredService<MarketplaceNotices>());
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    mismatched.AccessAsync("ayrport", "story_one", "sub-buyer", CancellationToken.None));
            }
        });
        (await Granted(setup)).Should().BeTrue();
        (await db.ScalarAsync("SELECT count(*) FROM market_binding")).Should().Be(1);
    }

    [PostgresFact]
    public async Task A_product_reads_what_a_person_owns_of_it_the_latest_purchase_first()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        async Task<string[]> Owned(string subject)
        {
            using var service = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
            var answer = await service.PostJsonAsync("/v1/commerce/purchases", new { product = "ayrport", accountSub = subject }, HttpStatusCode.OK);
            return [.. answer.GetProperty("resources").EnumerateArray().Select(resource => resource.GetString()!)];
        }
        var buyer = await Purchase(setup, stub);
        (await Owned(buyer.Sub)).Should().BeEmpty("nothing is paid yet");
        await Pay(setup, stub);
        // The others were paid before the story: a pass that was renewed since, and what isn't theirs (a tip, a refund, what has ended, another product's).
        await db.ScalarAsync("""
            WITH others(resource,product,kind,entitled,ends,days) AS (VALUES
                ('pass','ayrport','monthly',true,now()+interval '1 day',ARRAY[60,30]),('album','ayrport','sale',true,NULL,ARRAY[40]),
                ('thanks','ayrport','tip',true,NULL,ARRAY[1]),('returned','ayrport','sale',false,NULL,ARRAY[2]),
                ('ended','ayrport','monthly',true,now()-interval '1 day',ARRAY[3]),('model','chaox','sale',true,NULL,ARRAY[4])),
            orders AS (
              INSERT INTO market_orders(id,buyer,seller,product,resource,kind,offer,terms)
              SELECT gen_random_uuid(),o.buyer,o.seller,x.product,x.resource,x.kind,o.offer,o.terms FROM market_orders o CROSS JOIN others x
              RETURNING id,resource)
            INSERT INTO market_payments(charge,order_id,currency,gross,tax,refunded,disputed,payable,paid_at,release_at,review,entitled,valid_until)
            SELECT 'ch_'||x.resource||day,orders.id,p.currency,p.gross,p.tax,0,0,p.payable,p.paid_at-day*interval '1 day',p.release_at,false,x.entitled,x.ends
            FROM market_payments p CROSS JOIN others x JOIN orders USING (resource) CROSS JOIN unnest(x.days) AS day
            """);
        (await Owned(buyer.Sub)).Should().Equal("story_one", "album", "pass");
        (await Owned("sub-creator")).Should().BeEmpty("nobody owns what they sell");
        (await Owned("sub-nobody")).Should().BeEmpty();

        using var sibling = setup.Factory.ClientFor(TestTokens.Service("chaox-service"));
        await sibling.PostJsonAsync("/v1/commerce/purchases", new { product = "ayrport", accountSub = buyer.Sub }, HttpStatusCode.Forbidden);
        await buyer.Client.PostJsonAsync("/v1/commerce/purchases", new { product = "ayrport", accountSub = buyer.Sub }, HttpStatusCode.Unauthorized);
        using var product = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        await product.PostJsonAsync("/v1/commerce/purchases", new { product = "ayrport", accountSub = " " }, HttpStatusCode.BadRequest);
    }

    [PostgresFact]
    public async Task Recovery_matches_session_metadata_and_requeues_a_signed_event_once_with_operator_audit()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        var buyer = await Purchase(setup, stub);
        await db.ScalarAsync("UPDATE market_orders SET session_id=NULL");
        await setup.SendEventAsync("checkout.session.completed", new { id = "cs_story", @object = "checkout.session",
            metadata = new { marketplace_order = stub.Order.ToString("N"), installation = "other" } });
        (await db.ScalarAsync("SELECT count(*) FROM market_inbox")).Should().Be(0);
        await setup.SendEventAsync("checkout.session.completed",
            new { id = "cs_story", @object = "checkout.session", metadata = stub.Metadata }, "evt_recover");
        await Assert.ThrowsAsync<InvalidDataException>(() => Process(setup));
        await db.ScalarAsync("UPDATE market_inbox SET attempts=20,retry_at=now()");
        var admin = new TestUser(setup.Factory, "Operator");
        var recover = Market + "/operator/orders/" + stub.Order + "/recover";
        var retry = Market + "/operator/events/evt_recover/retry";
        var evidence = new { providerId = "cs_story" };
        await buyer.Client.PostJsonAsync(recover, evidence, HttpStatusCode.Forbidden);
        await buyer.Client.PostJsonAsync(retry, null, HttpStatusCode.Forbidden);
        using var stale = admin.SignedInAt(setup.Factory.Time.GetUtcNow().AddMinutes(-20));
        await stale.PostJsonAsync(retry, null, HttpStatusCode.Forbidden);
        var queue = (await admin.Client.GetJsonAsync(Market + "/operator")).GetProperty("queue");
        queue.EnumerateArray().Should().Contain(row => row.Str("reference") == "evt_recover");
        await admin.Client.PostJsonAsync(recover, new { providerId = "cs_other" }, HttpStatusCode.NotFound);
        (await db.ScalarAsync("SELECT count(*) FROM market_orders WHERE session_id IS NULL")).Should().Be(1);
        await admin.Client.PostJsonAsync(recover, evidence, HttpStatusCode.Accepted);
        await admin.Client.PostJsonAsync(retry, null, HttpStatusCode.Accepted);
        await admin.Client.PostJsonAsync(retry, null, HttpStatusCode.NotFound);
        (await Granted(setup)).Should().BeFalse();
        (await Process(setup)).Should().BeTrue();
        (await Granted(setup)).Should().BeTrue();
        (await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='confirm-session'")).Should().Be(1);
        (await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='retry-event' AND reference='evt_recover'")).Should().Be(1);
        (await db.ScalarAsync("SELECT count(*) FROM market_payments")).Should().Be(1);
    }

    [PostgresFact]
    public async Task Duplicate_webhooks_and_lost_transfer_response_book_one_move_then_reverse_only_the_refund_delta()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { DropTransferResponse = true };
        await using var setup = stub.Start(db);
        await Purchase(setup, stub);
        (await Granted(setup)).Should().BeFalse();
        await Pay(setup, stub);
        (await Granted(setup)).Should().BeTrue();
        (await Granted(setup, "sub-creator")).Should().BeFalse();
        using var sibling = setup.Factory.ClientFor(TestTokens.Service("chaox-service"));
        await sibling.PostJsonAsync(Access, new { product = "ayrport", resource = "story_one", accountSub = "sub-buyer" },
            HttpStatusCode.Forbidden);
        (await db.ScalarAsync("SELECT count(*) FROM market_journal")).Should().Be(1);
        (await Settle(setup)).Should().BeFalse("the refund window is still open");

        await db.ScalarAsync("UPDATE market_payments SET release_at=now() - interval '1 hour'");
        await Assert.ThrowsAsync<BillingProviderException>(() => Settle(setup));
        (await db.ScalarAsync("SELECT count(*) FROM market_moves WHERE provider_id IS NULL")).Should().Be(1);
        (await db.ScalarAsync("SELECT transferred FROM market_payments")).Should().Be(0);
        await db.ScalarAsync("UPDATE market_payments SET retry_at=now()");
        await db.ScalarAsync("UPDATE market_moves SET retry_at=now()");
        (await Settle(setup)).Should().BeTrue();
        (await Settle(setup)).Should().BeFalse();
        var attempts = stub.Calls.Where(c => c.Path == "/v1/transfers").ToArray();
        attempts.Should().HaveCount(2);
        attempts[1].Should().Be(attempts[0]);
        attempts[0].Field("amount").Should().Be("1800");
        attempts[0].Field("destination").Should().Be("acct_creator");
        attempts[0].Field("source_transaction").Should().Be("ch_story");
        (await db.ScalarAsync("SELECT transferred FROM market_payments")).Should().Be(1800);

        stub.Refunded = 1000;
        for (var i = 0; i < 2; i++)
        {
            await setup.SendEventAsync("charge.refunded", new { id = "ch_story", @object = "charge" });
            (await Process(setup)).Should().BeTrue();
            (await Settle(setup)).Should().Be(i == 0);
        }
        stub.Calls.Single(c => c.Path.EndsWith("/reversals", StringComparison.Ordinal)).Field("amount").Should().Be("900");
        (await db.ScalarAsync("SELECT transferred FROM market_payments")).Should().Be(900);
        (await db.ScalarAsync("SELECT reversed FROM market_moves WHERE provider_id='tr_story'")).Should().Be(900);
        (await db.ScalarAsync("SELECT count(*) FROM market_journal")).Should().Be(4);
        (await db.ScalarAsync("SELECT sum(seller) FROM market_journal")).Should().Be(0);
        (await db.ScalarAsync("SELECT sum(cash) FROM market_journal")).Should().Be(100);
        (await db.ScalarAsync("SELECT sum(cash) FROM market_balances")).Should().Be(100);
        (await db.ScalarAsync("SELECT count(*) FROM market_balances")).Should().Be(4);
    }

    [PostgresFact]
    public async Task An_uncertain_transfer_outside_the_retry_window_is_flagged_once_and_never_reissued()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { DropTransferResponse = true };
        await using var setup = stub.Start(db);
        await Purchase(setup, stub);
        await Pay(setup, stub);
        await db.ScalarAsync("UPDATE market_payments SET release_at=now()");
        await Assert.ThrowsAsync<BillingProviderException>(() => Settle(setup));
        await db.ScalarAsync("UPDATE market_moves SET created_at=now()-interval '2 days',retry_at=now()");
        for (var i = 0; i < 2; i++)
        {
            await setup.Factory.WithScopeAsync(sp => sp.GetRequiredService<MarketStore>().FlagUncertain(CancellationToken.None));
            await db.ScalarAsync("UPDATE market_payments SET retry_at=now()");
            await Settle(setup);
        }
        stub.Calls.Count(c => c.Path == "/v1/transfers").Should().Be(1);
        (await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='reconcile-transfer'")).Should().Be(1);
        (await db.ScalarAsync("SELECT count(*) FROM market_moves WHERE review")).Should().Be(1);
        (await db.ScalarAsync("SELECT transferred FROM market_payments")).Should().Be(0);

        var operation = stub.Calls.Single(c => c.Path == "/v1/transfers").Field("metadata[operation]");
        var confirm = Market + "/operator/moves/" + Guid.Parse(operation) + "/confirm";
        var evidence = new { providerId = "tr_story" };
        var admin = new TestUser(setup.Factory, "Operator");
        await new TestUser(setup.Factory, "Creator").Client.PostJsonAsync(confirm, evidence, HttpStatusCode.Forbidden);
        await admin.Client.PostJsonAsync(confirm, evidence, HttpStatusCode.OK);
        await admin.Client.PostJsonAsync(confirm, evidence, HttpStatusCode.NotFound);
        (await db.ScalarAsync("SELECT transferred FROM market_payments")).Should().Be(1800);
        (await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='confirm-transfer'")).Should().Be(1);
        stub.Calls.Count(c => c.Path == "/v1/transfers").Should().Be(1);
    }

    [PostgresFact]
    public async Task An_open_or_renewing_creator_membership_blocks_deletion_until_confirmed_closed()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { Recurring = true, Open = true };
        await using var setup = stub.Start(db);
        var buyer = await Purchase(setup, stub);
        var creator = new TestUser(setup.Factory, "Creator");
        static async Task Blocked(TestUser user)
        {
            var preview = await user.Client.GetJsonAsync("/api/account/deletion");
            preview.GetProperty("canDelete").GetBoolean().Should().BeFalse();
            preview.GetProperty("blockers").EnumerateArray().Single().Str("code").Should().Be("marketplace-membership");
            var result = await user.Client.PostJsonAsync("/api/account/delete",
                new { confirmation = user.Email }, HttpStatusCode.Conflict);
            result.Code().Should().Be("account-deletion-blocked");
        }

        await Blocked(buyer);
        stub.Open = false;
        await Pay(setup, stub);
        await Blocked(buyer);
        await Blocked(creator);
        await buyer.Client.PostJsonAsync(Market + "/orders/" + stub.Order + "/cancel", null, HttpStatusCode.OK);
        await Blocked(buyer);
        stub.Canceled = true;
        await setup.SendEventAsync("customer.subscription.deleted", new { id = "sub_story", @object = "subscription" });
        (await Process(setup)).Should().BeTrue();
        await buyer.Client.PostJsonAsync("/api/account/delete", new { confirmation = buyer.Email }, HttpStatusCode.NoContent);
        (await db.ScalarAsync("SELECT count(*) FROM market_payments")).Should().Be(1);
    }

    [PostgresFact]
    public async Task An_early_refund_reconciles_once_a_charge_is_bound()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        await Purchase(setup, stub);
        var e = new StripeEventInfo("evt_early", "refund.updated", "re_story", null, null, null) { Charge = "ch_story" };
        await setup.Factory.WithScopeAsync(async sp =>
        {
            var store = sp.GetRequiredService<MarketStore>();
            (await store.EnqueueAsync(e, CancellationToken.None)).Should().BeFalse();
            (await store.EnqueueAsync(e, CancellationToken.None)).Should().BeFalse();
        });
        (await Process(setup)).Should().BeFalse();
        await setup.SendEventAsync("checkout.session.completed",
            new { id = "cs_story", @object = "checkout.session", metadata = stub.Metadata });
        (await Process(setup)).Should().BeTrue();
        stub.Refunded = 2000;
        (await Process(setup)).Should().BeTrue();
        (await Process(setup)).Should().BeFalse();
        (await Granted(setup)).Should().BeFalse();
    }

    [PostgresFact]
    public async Task Recurring_refund_requests_belong_to_the_selected_receipt_and_buyers_cannot_see_payouts()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { Recurring = true };
        await using var setup = stub.Start(db);
        var buyer = await Purchase(setup, stub);
        await Pay(setup, stub);
        var path = $"{Market}/orders/{stub.Order}";
        var purchase = (await buyer.Client.GetJsonAsync(Market)).GetProperty("purchases").EnumerateArray().Single();
        foreach (var name in new[] { "payable", "transferred", "review", "pending", "release_at", "disputed" })
            purchase.TryGetProperty(name, out _).Should().BeFalse();
        var receipt = $"{Market}/receipts/{purchase.Str("receipt")}";
        (await buyer.Client.GetJsonAsync(receipt)).Str("url").Should().Be("https://pay.stripe.com/receipts/payment/story");
        (await buyer.Client.GetAsync(Market + "/receipts/ch_story")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        foreach (var other in new[] { "Creator", "Operator" })
            (await new TestUser(setup.Factory, other).Client.GetAsync(receipt)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await buyer.Client.PostJsonAsync(path + "/refund-request?receipt=unknown", null, HttpStatusCode.NotFound);
        await buyer.Client.PostJsonAsync(path + "/refund-request?receipt=" + purchase.Str("receipt"), null, HttpStatusCode.Accepted);
        var admin = new TestUser(setup.Factory, "Operator");
        (await Queue(admin)).Single(q => q.Str("kind") == "refund-request").Str("reference").Should().Be("ch_story");
        var resolve = $"{Market}/operator/refund-requests/ch_story/resolve";
        var decision = new { reason = "Reviewed in Stripe" };
        await buyer.Client.PostJsonAsync(resolve, decision, HttpStatusCode.Forbidden);
        await admin.Client.PostJsonAsync(resolve, new { reason = "" }, HttpStatusCode.BadRequest);
        await admin.Client.PostJsonAsync(resolve, decision, HttpStatusCode.NoContent);
        await admin.Client.PostJsonAsync(resolve, decision, HttpStatusCode.NotFound);
        (await Queue(admin)).Should().NotContain(q => q.Str("kind") == "refund-request");
        (await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='resolve-refund' AND note='Reviewed in Stripe'"))
            .Should().Be(1);
        (await db.ScalarAsync("SELECT refunded FROM market_payments WHERE charge='ch_story'")).Should().Be(0);
        // Before receipt-based requests, the buyer could only identify the order. A later
        // renewal must not create a second pending request or inherit the historical request.
        await db.ScalarAsync("""
            INSERT INTO market_audit(actor,action,reference,created_at)
              SELECT o.buyer,'refund-request',o.id::text,p.paid_at+interval '1 minute'
              FROM market_orders o JOIN market_payments p ON p.order_id=o.id WHERE p.charge='ch_story';
            INSERT INTO market_payments(charge,order_id,currency,gross,tax,refunded,disputed,payable,
                                        paid_at,release_at,review,entitled)
              SELECT 'ch_next',order_id,currency,gross,tax,0,0,payable,now()+interval '1 month',
                     now()+interval '2 months',false,true FROM market_payments WHERE charge='ch_story'
            """);
        (await Queue(admin)).Single(q => q.Str("kind") == "refund-request").Str("reference").Should().Be(stub.Order.ToString());
        var exported = (await buyer.Client.GetJsonAsync("/api/account/export")).GetProperty("marketplace")
            .GetProperty("orders").EnumerateArray().OrderBy(order => order.GetProperty("paidAt").GetDateTimeOffset()).ToArray();
        exported.Should().HaveCount(2);
        exported[0].GetProperty("refundRequestedAt").GetDateTimeOffset()
            .Should().Be(exported[0].GetProperty("paidAt").GetDateTimeOffset().AddMinutes(1));
        exported[1].GetProperty("refundRequestedAt").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        await admin.Client.PostJsonAsync($"{Market}/operator/refund-requests/{stub.Order}/resolve", decision, HttpStatusCode.NoContent);
        (await Queue(admin)).Should().NotContain(q => q.Str("kind") == "refund-request");
        await db.ScalarAsync("UPDATE market_orders SET closed=true");
        await buyer.Client.PostJsonAsync(path + "/cancel", null, HttpStatusCode.NotFound);
    }

    [PostgresFact]
    public async Task Deletion_waits_for_unresolved_checkout_then_for_the_creators_settlement()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { Open = true };
        await using var setup = stub.Start(db);
        var buyer = await Purchase(setup, stub);
        var creator = new TestUser(setup.Factory, "Creator");
        async Task<bool> MayLeave(TestUser user) =>
            (await user.Client.GetJsonAsync("/api/account/deletion")).GetProperty("canDelete").GetBoolean();
        (await MayLeave(buyer)).Should().BeFalse();
        (await MayLeave(creator)).Should().BeFalse();
        stub.Open = false;
        await Pay(setup, stub);
        (await MayLeave(buyer)).Should().BeTrue();
        (await MayLeave(creator)).Should().BeFalse();
        await SettleNow(setup, db);
        (await MayLeave(creator)).Should().BeTrue();
    }

    [PostgresFact]
    public async Task A_one_time_purchase_does_not_block_account_deletion()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        var buyer = await Purchase(setup, stub);
        await Pay(setup, stub);
        await buyer.Client.PostJsonAsync("/api/account/delete", new { confirmation = buyer.Email }, HttpStatusCode.NoContent);
        (await db.ScalarAsync("SELECT count(*) FROM market_payments")).Should().Be(1);
    }

    [PostgresFact]
    public async Task Checkout_cannot_insert_an_order_if_deletion_won_after_the_creator_lookup()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { Recurring = true };
        await using var setup = stub.Start(db);
        var creator = new TestUser(setup.Factory, "Creator");
        await creator.Client.PostJsonAsync(Market + "/enroll", new { country = "US" }, HttpStatusCode.OK);
        var buyer = new TestUser(setup.Factory, "Buyer");
        var buyerId = await buyer.AccountIdAsync();
        (await Granted(setup, buyer.Sub)).Should().BeFalse();
        await setup.Factory.WithScopeAsync(async services =>
        {
            var store = services.GetRequiredService<MarketStore>();
            var seller = await store.SellerAsync(creator.Sub, CancellationToken.None);
            var policy = services.GetRequiredService<IOptions<MarketplaceOptions>>().Value;
            var terms = new OrderTerms(policy.Offers["story"], new FeeSnapshot(1000, 0), 1,
                seller!.StripeId!, "US", "studio", false, "https://example.test/marketplace", false, "usd");
            await creator.Client.PostJsonAsync("/api/account/delete", new { confirmation = creator.Email }, HttpStatusCode.NoContent);
            await Assert.ThrowsAsync<Accounts.Domain.Common.DomainException>(() =>
                store.StartAsync(stub.Order, buyerId, seller, "story", terms,
                    services.GetRequiredService<MarketplaceStripe>(), CancellationToken.None));
        });
        (await db.ScalarAsync("SELECT count(*) FROM market_orders")).Should().Be(0);
        stub.Calls.Should().NotContain(c => c.Path == "/v1/checkout/sessions");
    }

    [PostgresFact]
    public async Task Invoice_before_checkout_routes_to_membership_only_and_expiry_removes_access()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { Recurring = true };
        await using var setup = stub.Start(db);
        var buyer = await Purchase(setup, stub);
        stub.DeliveryRequests.Single().Should().Be(("sale", "story_one", "operator-v1", buyer.Sub));
        var invoice = new
        {
            id = "in_story", @object = "invoice",
            parent = new { subscription_details = new { subscription = "sub_story", metadata = stub.Metadata } }
        };
        (await setup.SendEventAsync("invoice.paid", invoice)).Should().Be("marketplace");
        (await Process(setup)).Should().BeTrue();
        (await Granted(setup)).Should().BeTrue();
        await Pay(setup, stub);
        (await db.ScalarAsync("SELECT count(*) FROM market_payments")).Should().Be(1);
        (await db.ScalarAsync("SELECT count(*) FROM market_journal")).Should().Be(1);
        (await db.ScalarAsync("SELECT count(*) FROM market_orders WHERE subscription='sub_story'")).Should().Be(1);
        var cancel = Market + "/orders/" + stub.Order + "/cancel";
        await new TestUser(setup.Factory, "Other").Client.PostJsonAsync(cancel, null, HttpStatusCode.NotFound);
        await buyer.Client.PostJsonAsync(cancel, null, HttpStatusCode.OK);
        stub.Calls.Single(c => c.Path == "/v1/subscriptions/sub_story" && c.Body.Length > 0)
            .Field("cancel_at_period_end").Should().Be("true");
        (await Granted(setup)).Should().BeTrue("paid-through access survives cancellation");
        stub.Canceled = true;
        await setup.SendEventAsync("customer.subscription.deleted", new { id = "sub_story", @object = "subscription" });
        (await Process(setup)).Should().BeTrue();
        (await db.ScalarAsync("SELECT count(*) FROM market_orders WHERE closed")).Should().Be(1);
        await buyer.Client.PostJsonAsync(Market + "/checkout",
            new { offer = "story", revision = 2, attempt = Guid.NewGuid() }, HttpStatusCode.Conflict);
        (await Process(setup)).Should().BeTrue("reconcile the entire paid invoice history on cancellation");
        (await Process(setup)).Should().BeFalse();
        stub.Calls.Should().Contain(c => c.Path == "/v1/invoices");
        await db.ScalarAsync("UPDATE market_payments SET valid_until=now()-interval '1 second'");
        (await Granted(setup)).Should().BeFalse();
    }

    [PostgresFact]
    public async Task A_buyer_can_cancel_a_mapped_subscription_while_its_first_receipt_is_pending()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub
        {
            Recurring = true,
            AdjustmentPage = _ => throw new InvalidDataException("Receipt unavailable")
        };
        await using var setup = stub.Start(db);
        var buyer = await Purchase(setup, stub);
        async Task<System.Text.Json.JsonElement> View() => await buyer.Client.GetJsonAsync(Market);
        (await View()).GetProperty("memberships").GetArrayLength().Should().Be(0);
        await Assert.ThrowsAsync<InvalidDataException>(() => Pay(setup, stub));
        (await db.ScalarAsync("SELECT count(*) FROM market_orders WHERE subscription='sub_story'")).Should().Be(1);
        (await db.ScalarAsync("SELECT count(*) FROM market_payments")).Should().Be(0);

        var order = (await View()).GetProperty("memberships").EnumerateArray().Single();
        order.GetProperty("id").GetGuid().Should().Be(stub.Order);
        order.GetProperty("gross").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        (await Granted(setup)).Should().BeFalse();
        var path = Market + "/orders/" + stub.Order;
        await buyer.Client.PostJsonAsync(path + "/refund-request", null, HttpStatusCode.NotFound);
        await buyer.Client.PostJsonAsync(path + "/cancel", null, HttpStatusCode.OK);
        stub.Calls.Single(c => c.Path == "/v1/subscriptions/sub_story" && c.Body.Length > 0)
            .Field("cancel_at_period_end").Should().Be("true");
        // It stays until its time is over, and says that it ends. A second click changes nothing.
        order.GetProperty("ending").GetBoolean().Should().BeFalse();
        await buyer.Client.PostJsonAsync(path + "/cancel", null, HttpStatusCode.OK);
        (await View()).GetProperty("memberships").EnumerateArray().Single().GetProperty("ending").GetBoolean().Should().BeTrue();
        (await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='cancel-membership'")).Should().Be(1);
    }

    [PostgresFact]
    public async Task A_buyer_can_find_a_renewing_membership_beyond_the_latest_hundred_orders()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { Recurring = true };
        await using var setup = stub.Start(db);
        var buyer = await Purchase(setup, stub);
        await Pay(setup, stub);
        await db.ScalarAsync("""
            WITH tips AS (
              INSERT INTO market_orders(id,buyer,seller,product,resource,kind,offer,terms)
              SELECT gen_random_uuid(),buyer,seller,product,resource,'tip',offer,terms
              FROM market_orders CROSS JOIN generate_series(1,120) RETURNING id)
            INSERT INTO market_payments(charge,order_id,currency,gross,tax,refunded,disputed,payable,paid_at,release_at,review,entitled)
              SELECT 'ch_tip_'||row_number() OVER (),tips.id,currency,gross,tax,0,0,payable,now()+interval '1 day',
                     now()+interval '2 months',false,false
              FROM market_payments CROSS JOIN (SELECT id FROM tips ORDER BY id LIMIT 100) tips;
            """);
        // The first 100 tips were paid, all in the same second. The others were left at Stripe's page and are no purchase or sale.
        var page = await buyer.Client.GetJsonAsync(Market);
        page.GetProperty("memberships").EnumerateArray().Single().GetProperty("id").GetGuid().Should().Be(stub.Order);
        page.GetProperty("sales").GetArrayLength().Should().Be(0);
        var seen = new List<string>();
        for (var rows = page.GetProperty("purchases"); rows.GetArrayLength() > 0;
             rows = await buyer.Client.GetJsonAsync(Market + "/purchases?after=" + seen[^1]))
            seen.AddRange(rows.EnumerateArray().Select(r => r.Str("receipt")));
        seen.Should().HaveCount(101).And.OnlyHaveUniqueItems();
        foreach (var name in new[] { "Creator", "Operator", "Other" })
        {
            var client = new TestUser(setup.Factory, name).Client;
            var view = await client.GetJsonAsync(Market);
            view.GetProperty("memberships").GetArrayLength().Should().Be(0);
            view.GetProperty("purchases").GetArrayLength().Should().Be(0);
            view.GetProperty("sales").GetArrayLength().Should().Be(name == "Creator" ? 100 : 0);
            (await client.GetJsonAsync(Market + "/purchases?after=" + seen[0])).GetArrayLength().Should().Be(0);
            (await client.GetAsync(Market + "/orders/" + stub.Order)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        (await buyer.Client.GetJsonAsync(Market + "/orders/" + stub.Order)).EnumerateArray().Single()
            .Str("receipt").Should().Be(seen[^1]);
        await buyer.Client.PostJsonAsync(Market + "/orders/" + stub.Order + "/cancel", null, HttpStatusCode.OK);
    }

    [PostgresFact]
    public async Task Open_dispute_holds_access_and_transfer_until_a_verified_win()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { DisputeStatus = "needs_response" };
        await using var setup = stub.Start(db);
        await Purchase(setup, stub);
        await Pay(setup, stub);
        await db.ScalarAsync("UPDATE market_payments SET release_at=now()");
        (await Granted(setup)).Should().BeFalse();
        (await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE pending")).Should().Be(1);
        (await Settle(setup)).Should().BeFalse();
        stub.Calls.Should().NotContain(c => c.Path == "/v1/transfers");

        stub.DisputeStatus = "won";
        await setup.SendEventAsync("charge.dispute.closed",
            new { id = "dp_story", @object = "dispute", charge = "ch_story" });
        (await Process(setup)).Should().BeTrue();
        (await Granted(setup)).Should().BeTrue();
        (await Settle(setup)).Should().BeTrue();
        (await db.ScalarAsync("SELECT transferred FROM market_payments")).Should().Be(1800);
        stub.Calls.Count(c => c.Path == "/v1/transfers").Should().Be(1);
    }

    [PostgresFact]
    public async Task Cross_border_eligibility_is_rechecked_and_balance_currency_controls_the_transfer()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub
        {
            OperatorCountry = "GB", SellerCountry = "DE", BankCurrency = "eur",
            SettlementCurrency = "gbp", Settled = 1541
        };
        await using var setup = stub.Start(db);
        await Purchase(setup,stub);
        await Pay(setup,stub);
        await db.ScalarAsync("UPDATE market_payments SET release_at=now()");
        stub.EnabledForPayouts = false;
        (await Settle(setup)).Should().BeTrue();
        await db.ScalarAsync("UPDATE market_payments SET retry_at=now()");
        stub.EnabledForPayouts = true;
        stub.FullAgreement = false;
        (await Settle(setup)).Should().BeTrue();
        stub.Calls.Should().NotContain(c => c.Path == "/v1/transfers");
        stub.FullAgreement = true;
        await db.ScalarAsync("UPDATE market_payments SET retry_at=now()");
        (await Settle(setup)).Should().BeTrue();
        var transfer = stub.Calls.Single(c => c.Path == "/v1/transfers");
        transfer.Field("currency").Should().Be("gbp");
        transfer.Field("amount").Should().Be("1387");
        (await db.ScalarAsync("SELECT sum(cash) FROM market_balances WHERE currency='gbp'")).Should().Be(154);
        (await db.ScalarAsync("SELECT sum(cash) FROM market_journal WHERE currency='usd'")).Should().Be(200);
    }

    [PostgresFact]
    public async Task A_Canadian_creator_receives_the_tip_without_creating_a_purchase_grant()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { Tip = true, SellerCountry = "CA", BankCurrency = "cad" };
        await using var setup = stub.Start(db);
        await Purchase(setup,stub);
        stub.DeliveryRequests.Should().BeEmpty();
        await Pay(setup,stub);
        (await Granted(setup)).Should().BeFalse();
        (await db.ScalarAsync("SELECT count(*) FROM market_permits")).Should().Be(0);
        await db.ScalarAsync("UPDATE market_payments SET release_at=now()");
        (await Settle(setup)).Should().BeTrue();
        stub.Calls.Single(c => c.Path == "/v1/transfers").Field("amount").Should().Be("2000");
    }

    [PostgresFact]
    public async Task Failed_recurring_checkout_is_released_only_after_terminal_subscription_confirmation()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { Recurring = true, Unpaid = true };
        await using var setup = stub.Start(db);
        await Purchase(setup,stub);
        var session = new { id="cs_story", @object="checkout.session", metadata=stub.Metadata };
        await setup.SendEventAsync("checkout.session.completed",session);
        (await Process(setup)).Should().BeTrue();
        (await db.ScalarAsync("SELECT count(*) FROM market_orders WHERE closed")).Should().Be(0);
        stub.Canceled = true;
        await setup.SendEventAsync("checkout.session.async_payment_failed",session);
        (await Process(setup)).Should().BeTrue();
        (await db.ScalarAsync("SELECT count(*) FROM market_orders WHERE closed")).Should().Be(1);
        (await Granted(setup)).Should().BeFalse();
    }

    [PostgresFact]
    public async Task Provider_confirmed_expired_checkout_closes_the_order_without_grant_or_transfer()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { Expired = true };
        await using var setup = stub.Start(db);
        await Purchase(setup, stub);
        await setup.SendEventAsync("checkout.session.expired",
            new { id = "cs_story", @object = "checkout.session", metadata = stub.Metadata });
        (await Process(setup)).Should().BeTrue();
        (await db.ScalarAsync("SELECT count(*) FROM market_orders WHERE closed")).Should().Be(1);
        (await db.ScalarAsync("SELECT count(*) FROM market_payments")).Should().Be(0);
        (await Granted(setup)).Should().BeFalse();
        (await Settle(setup)).Should().BeFalse();
    }
}
