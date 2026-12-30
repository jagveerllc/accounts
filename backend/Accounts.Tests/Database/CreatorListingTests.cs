using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Accounts.Api.Startup;
using Accounts.Application.Commerce;
using Microsoft.Extensions.Options;
using Accounts.Application.Entitlements;
using Accounts.Domain.Entitlements;
using Accounts.Infrastructure.Commerce;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using Jagveer.Platform.Contracts.Accounts;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Database;

public partial class PostgresMarketplaceTests
{
    private const string Listings = "/v1/commerce/listings";
    private const string Quote = "/v1/commerce/quote";
    private static CommerceListingRequest Work(string workspace, string subject, string kind = "sale", string type = "story") =>
        new($"title-{Guid.NewGuid():N}", kind, subject, workspace, Guid.NewGuid().ToString())
        {
            Product = "ayrport", Action = "offer", Label = "A winter tale", ArtifactType = type, Amount = 2000, PolicyRevision = 1
        };

    [PostgresFact]
    public async Task CreatorListing_withdrawal_blocks_an_inflight_offer_and_keeps_what_a_review_approved()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings() };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var seller = new TestUser(setup.Factory, "Applicant");
        await CreatorTest.Enroll(setup, seller);
        var work = Work(await seller.PersonalIdAsync(), seller.Sub) with { Rating = "general" };
        async Task Offer(CommerceListingRequest offer, int revision, string state) => Assert.Equal(state,
            (await client.PostJsonAsync(Listings, offer with { Revision = revision }, HttpStatusCode.OK)).Str("state"));
        async Task Withdraw(Guid receipt) => await client.PostJsonAsync(Listings + "/withdraw",
            new CommerceWithdrawal(work.Product, work.Resource, work.Version, receipt), HttpStatusCode.OK);

        // Taken back before a review, it leaves the queue and needs one when it returns.
        await Offer(work, 0, "pending");
        var receipt = Guid.NewGuid();
        await Withdraw(receipt);
        var status = await client.PostJsonAsync(Listings + "/status", work, HttpStatusCode.OK);
        Assert.Equal("paused", status.Str("state"));
        Assert.Equal(JsonValueKind.Null, status.GetProperty("approved").ValueKind);
        await client.PostJsonAsync(Listings, work with { Revision = 1 }, HttpStatusCode.Conflict);
        await Offer(work, 2, "pending");
        await Withdraw(receipt);

        // Approval puts it on sale. The same title goes back on sale by itself, at any price.
        await CreatorTest.Review(setup, "accept", work.Resource);
        await Withdraw(Guid.NewGuid());
        await client.PostJsonAsync(Listings, work with { Revision = 3 }, HttpStatusCode.Conflict);
        await Offer(work with { Amount = 1500 }, 4, "active");
        await Offer(work with { Action = "price", Amount = 1800, Label = null, Rating = null }, 5, "active");
        await Offer(work with { Action = "pause", Amount = null, ArtifactType = null }, 6, "paused");
        await Offer(work, 7, "active");
        Assert.Equal(work.Version, (await client.PostJsonAsync(Listings + "/status", work, HttpStatusCode.OK)).Str("approved"));

        // Anything a reviewer hasn't seen waits for them, and the approved title doesn't have to.
        await Offer(work with { Rating = "mature" }, 8, "pending");
        await Offer(work, 9, "active");
        await Offer(work with { Label = "Another tale" }, 10, "pending");
        await Offer(work with { Version = Guid.NewGuid().ToString() }, 11, "pending");
        await Offer(work, 12, "active");
        await client.PostJsonAsync(Listings, work with { Revision = 13, Rating = "unrated" }, HttpStatusCode.BadRequest);

        await CreatorTest.Review(setup, "restrict", work.Resource, "Please contact us.");
        foreach (var action in new[] { "offer", "price", "pause" })
            await client.PostJsonAsync(Listings, work with { Revision = 13, Action = action }, HttpStatusCode.Forbidden);
        await CreatorTest.Review(setup, "restore", work.Resource);
        Assert.Equal("active", (await client.PostJsonAsync(Listings + "/status", work, HttpStatusCode.OK)).Str("state"));
    }

    [PostgresFact]
    public async Task CreatorListing_status_says_what_the_seller_still_has_to_do()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings() };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var seller = new TestUser(setup.Factory, "Applicant");
        var work = Work(await seller.PersonalIdAsync(), seller.Sub);
        async Task Step(string step) => Assert.Equal(step,
            (await client.PostJsonAsync(Listings + "/status", work with { Version = "none" }, HttpStatusCode.OK)).Str("seller"));
        await Step("apply");
        await seller.Client.PostJsonAsync(Market + "/apply", CreatorTest.Application(), HttpStatusCode.OK);
        await Step("review");
        await CreatorTest.Review(setup, "admit", await seller.AccountIdAsync());
        await Step("payouts");
        await seller.Client.PostJsonAsync(Market + "/enroll", new { country = "US" }, HttpStatusCode.OK);
        await Step("ready");
        await CreatorTest.Review(setup, "suspend", await seller.AccountIdAsync(), "Please contact us.");
        await Step("attention");
    }

    private static async Task<CommerceListingRequest> PublishWork(BillingSetup setup, HttpClient client, CommerceListingRequest work)
    {
        var submitted = await client.PostJsonAsync(Listings, work, HttpStatusCode.OK);
        Assert.Equal("pending", submitted.Str("state"));
        await CreatorTest.Review(setup, "accept", work.Resource);
        var live = await client.PostJsonAsync(Listings + "/status", work, HttpStatusCode.OK);
        Assert.Equal("active", live.Str("state"));
        return work with { Revision = live.GetProperty("revision").GetInt32() };
    }

    [PostgresFact]
    public async Task CreatorListing_requires_a_current_owner_and_approval_for_each_new_work_or_release()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings() };
        await using var setup = stub.Start(db);
        using var service = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var creator = new TestUser(setup.Factory, "Applicant");
        var other = new TestUser(setup.Factory, "Other");
        var work = Work(await creator.PersonalIdAsync(), creator.Sub);
        await service.PostJsonAsync(Listings, work, HttpStatusCode.Forbidden);
        await CreatorTest.Enroll(setup, creator);
        await creator.Client.PostJsonAsync(Listings, work, HttpStatusCode.Unauthorized);
        await service.PostJsonAsync(Listings, work with { Product = "chaox" }, HttpStatusCode.Forbidden);
        await service.PostJsonAsync(Listings, work with { WorkspaceId = await other.PersonalIdAsync() }, HttpStatusCode.Forbidden);
        await service.PostJsonAsync(Listings, work with { Resource = "story_one" }, HttpStatusCode.Conflict);
        foreach (var invalid in new[] { work with { Amount = 98 }, work with { Amount = 20000 },
            work with { Kind = "monthly" }, work with { ArtifactType = "unrecognized" } })
            await service.PostJsonAsync(Listings, invalid, HttpStatusCode.BadRequest);
        foreach (var type in new[] { "game", "track", "image", "poem" })
        {
            var item = Work(work.WorkspaceId, creator.Sub, type: type) with { Amount = 99 };
            var result = await service.PostJsonAsync(Listings, item, HttpStatusCode.OK);
            Assert.Equal(10, result.GetProperty("fee").GetInt64());
            await service.PostJsonAsync(Listings, item with { Action = "publish", Revision = 1 }, HttpStatusCode.Conflict);
            await service.PostJsonAsync(Listings, item with { Action = "pause", Revision = 1 }, HttpStatusCode.Conflict);
        }

        var live = await PublishWork(setup, service, work);
        await setup.Factory.WithScopeAsync(async sp =>
        {
            var conflicting = new MarketplaceOptions();
            conflicting.Offers["configured"] = new SaleOffer { Product = live.Product, Resource = live.Resource };
            await Assert.ThrowsAsync<InvalidOperationException>(() => MarketStore.CheckLegacyResourcesAsync(
                sp.GetRequiredService<AccountsDbContext>(), conflicting, default));
            return true;
        });
        var edited = live with { Label = "A summer tale", Amount = 1200 };
        var submitted = await service.PostJsonAsync(Listings, edited, HttpStatusCode.OK);
        Assert.Equal("pending", submitted.Str("state"));
        await CreatorTest.Review(setup, "return", work.Resource, "Please clarify the license.");
        var rejected = await service.PostJsonAsync(Listings + "/status", edited, HttpStatusCode.OK);
        Assert.Equal("rejected", rejected.Str("state"));
        Assert.Equal("Please clarify the license.", rejected.Str("reason"));
        await service.PostJsonAsync(Listings, edited with
        {
            Revision = 2, Version = Guid.NewGuid().ToString()
        }, HttpStatusCode.OK);
        Assert.Equal(3, await db.ScalarAsync("SELECT max(revision) FROM market_revisions"));
        Assert.DoesNotContain(stub.Calls, c => c.Path == "/v1/checkout/sessions");
    }

    [PostgresFact]
    public async Task CreatorListing_stale_quotes_fail_and_paid_access_survives_repricing_withdrawal_and_new_releases()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var service = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var creator = new TestUser(setup.Factory, "Applicant");
        await CreatorTest.Enroll(setup, creator);
        var work = Work(await creator.PersonalIdAsync(), creator.Sub) with { Amount = 1900 };
        var live = await PublishWork(setup, service, work);
        var buyer = new TestUser(setup.Factory, "Reader");
        await buyer.MeAsync();
        var request = new CommerceQuoteRequest(work.Product, work.Resource, work.Version, buyer.Sub);
        async Task<JsonElement> Read(CommerceQuoteRequest body) => await service.PostJsonAsync(Quote, body, HttpStatusCode.OK);
        object Body(JsonElement price) => new
        {
            offer = price.Str("id"), revision = price.GetProperty("revision").GetInt32(),
            termsVersion = price.Str("termsVersion"), adult = true, country = "US", attempt = stub.Order
        };
        var preview = (await Read(request with { AccountSub = null })).GetProperty("offers").EnumerateArray().Single();
        await service.PostJsonAsync(Access, request, HttpStatusCode.OK);
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_quotes"));
        await buyer.Client.PostJsonAsync(Market + "/checkout", Body(preview), HttpStatusCode.Conflict);
        Assert.Empty((await Read(request with { Version = "other" })).GetProperty("offers").EnumerateArray());
        var stale = (await Read(request)).GetProperty("offers").EnumerateArray().Single();
        var change = live with { Action = "price", Amount = 2000 };
        var responses = await Task.WhenAll(service.PostAsJsonAsync(Listings, change), service.PostAsJsonAsync(Listings, change));
        Assert.Single(responses, x => x.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, x => x.StatusCode == HttpStatusCode.Conflict);
        await buyer.Client.PostJsonAsync(Market + "/checkout", Body(stale), HttpStatusCode.Conflict);
        var latest = (await Read(request)).GetProperty("offers").EnumerateArray().Single();
        await buyer.Client.PostJsonAsync(Market + "/checkout", Body(stale), HttpStatusCode.Conflict);
        await buyer.Client.PostJsonAsync(Market + "/checkout", new
        {
            offer = latest.Str("id"), revision = 2, attempt = stub.Order
        }, HttpStatusCode.Conflict);
        await db.ScalarAsync("UPDATE market_quotes SET expires_at=now()-interval '1 minute'");
        await buyer.Client.PostJsonAsync(Market + "/checkout", Body(latest), HttpStatusCode.Conflict);
        await Read(request);
        await CreatorTest.Review(setup, "terms", "policy", "commission=1100");
        Assert.Empty((await Read(request)).GetProperty("offers").EnumerateArray());
        Assert.Equal(1,await db.ScalarAsync("SELECT count(*) FROM market_seller_consents"));
        var blockedListing = await service.PostJsonAsync(Listings+"/status",work,HttpStatusCode.OK);
        Assert.Equal("attention",blockedListing.Str("seller"));
        var program = (await creator.Client.GetJsonAsync(Market)).GetProperty("creatorProgram");
        Assert.NotEqual(program.Str("terms"),program.GetProperty("application").Str("terms"));
        var revision = program.GetProperty("application").GetProperty("revision").GetInt32();
        await creator.Client.PostJsonAsync(Market+"/apply",CreatorTest.Application(revision,2),HttpStatusCode.OK);
        await CreatorTest.Review(setup,"admit",await creator.AccountIdAsync());
        Assert.Equal(2,await db.ScalarAsync("SELECT count(*) FROM market_seller_consents"));
        await service.PostJsonAsync(Listings, change with { Revision=2 }, HttpStatusCode.Conflict);
        await service.PostJsonAsync(Listings, change with { Revision=2, PolicyRevision=null }, HttpStatusCode.Conflict);
        live = live with { PolicyRevision=2 };
        change = change with { PolicyRevision=2 };
        await buyer.Client.PostJsonAsync(Market + "/checkout", Body(latest), HttpStatusCode.Conflict);
        await Read(request);
        await buyer.Client.PostJsonAsync(Market + "/checkout", Body(latest), HttpStatusCode.Conflict);
        var price = (await buyer.Client.GetJsonAsync(Market)).GetProperty("offers").EnumerateArray()
            .Single(p => p.Str("resource") == work.Resource);
        Assert.Equal(220, price.GetProperty("fee").GetInt64());
        foreach (var (adult, country) in new[] { (false, "US"), (true, "CA") })
            await buyer.Client.PostJsonAsync(Market + "/checkout", new
            {
                offer = price.Str("id"), revision = 2, attempt = stub.Order,
                termsVersion = price.Str("termsVersion"), adult, country
            }, HttpStatusCode.BadRequest);
        Assert.DoesNotContain(stub.Calls, c => c.Path == "/v1/checkout/sessions");
        stub.CanDeliver = false;
        var blocked = await buyer.Client.PostJsonAsync(Market + "/checkout", Body(price), HttpStatusCode.Conflict);
        Assert.Equal("product-check-required",blocked.Code());
        Assert.Equal(0,await db.ScalarAsync("SELECT count(*) FROM market_orders"));
        Assert.DoesNotContain(stub.Calls, c => c.Path == "/v1/checkout/sessions");
        stub.CanDeliver = true;
        for (var i = 0; i < 2; i++) await buyer.Client.PostJsonAsync(Market + "/checkout", Body(price), HttpStatusCode.OK);
        Assert.Single(stub.Calls, c => c.Path == "/v1/checkout/sessions");
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_orders"));

        // A payment captured just before the pause must be honored even if its webhook arrives later.
        var pause = live with { Revision = 2, Action = "pause" };
        await service.PostJsonAsync(Listings, pause, HttpStatusCode.OK);
        stub.Open = false;
        await Pay(setup, stub);
        var owned = await Read(request);
        Assert.True(owned.GetProperty("granted").GetBoolean());
        Assert.Empty(owned.GetProperty("offers").EnumerateArray());
        await service.PostJsonAsync(Listings, live with { Revision = 3, Amount = 2000 }, HttpStatusCode.OK);
        await service.PostJsonAsync(Listings, change with { Revision = 4, Amount = 2700 }, HttpStatusCode.OK);
        var withdrawal = new CommerceWithdrawal(request.Product, request.Resource, request.Version, Guid.NewGuid());
        await service.PostJsonAsync(Listings + "/withdraw", withdrawal, HttpStatusCode.OK);
        await service.PostJsonAsync(Listings + "/withdraw", withdrawal, HttpStatusCode.OK);
        Assert.Equal(6, await db.ScalarAsync("SELECT count(*) FROM market_revisions"));
        Assert.True((await Read(request with { Version = "replacement" })).GetProperty("granted").GetBoolean());
        Assert.True((await service.PostJsonAsync(Access, request, HttpStatusCode.OK)).GetProperty("granted").GetBoolean());
        var receipt = (await buyer.Client.GetJsonAsync(Market + "/purchases")).EnumerateArray().Single();
        Assert.Equal(2000, receipt.GetProperty("gross").GetInt64());
        Assert.Equal(14, receipt.GetProperty("refund_days").GetInt32());
        Assert.Equal(1, await db.ScalarAsync("""
            SELECT count(*) FROM market_orders WHERE terms->'creator'->>'adult'='true'
              AND terms->'creator'->>'buyerCountry'='US' AND terms->'creator'->'policy'->>'basisPoints'='1100'
            """));
        Assert.Equal(2, receipt.GetProperty("revision").GetInt32());
        Assert.Equal(work.Version, receipt.Str("version"));
        Assert.Equal(price.Str("termsVersion"), receipt.Str("terms_version"));
        Assert.Empty((await buyer.Client.GetJsonAsync(Market + "/purchases?after=" + receipt.Str("receipt"))).EnumerateArray());
        var statement = (await creator.Client.GetJsonAsync(Market)).GetProperty("sales").EnumerateArray().Single();
        Assert.Equal(220, statement.GetProperty("platform_fee").GetInt64());
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("platform_fee").ValueKind);
        var sold = (await creator.Client.GetJsonAsync("/api/account/export")).GetProperty("marketplace");
        Assert.Equal(6, sold.GetProperty("listingRevisions").GetArrayLength());
        Assert.Equal(2, sold.GetProperty("consents").GetArrayLength());
        Assert.Equal("approved", sold.GetProperty("application").Str("status"));
        Assert.DoesNotContain(buyer.Sub, sold.GetRawText());
        Assert.DoesNotContain("buyerCountry", sold.GetRawText());
        var bought = (await buyer.Client.GetJsonAsync("/api/account/export")).GetProperty("marketplace");
        Assert.Single(bought.GetProperty("quotes").EnumerateArray());
        Assert.Equal("US", bought.GetProperty("orders")[0].Str("buyerCountry"));
        Assert.Empty(bought.GetProperty("listingRevisions").EnumerateArray());
        Assert.DoesNotContain(creator.Sub, bought.GetRawText());
    }

    [PostgresFact]
    public async Task CreatorListing_tip_is_optional_and_never_unlocks_the_work()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings() };
        await using var setup = stub.Start(db);
        using var service = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var creator = new TestUser(setup.Factory, "Applicant");
        await CreatorTest.Enroll(setup, creator);
        var tip = await PublishWork(setup, service, Work(await creator.PersonalIdAsync(), creator.Sub, "tip", "track"));
        var buyer = new TestUser(setup.Factory, "Listener");
        await buyer.MeAsync();
        var request = new CommerceQuoteRequest(tip.Product, tip.Resource, tip.Version, buyer.Sub);
        var price = (await service.PostJsonAsync(Quote, request, HttpStatusCode.OK)).GetProperty("offers").EnumerateArray().Single();
        Assert.Equal("tip", price.Str("kind"));
        await buyer.Client.PostJsonAsync(Market + "/checkout", new
        {
            offer = price.Str("id"), revision = tip.Revision, termsVersion = price.Str("termsVersion"), adult = true, country = "US", attempt = stub.Order
        }, HttpStatusCode.OK);
        await Pay(setup, stub);
        var session = Assert.Single(stub.Calls, c => c.Path == "/v1/checkout/sessions");
        Assert.Contains("tip", session.Field("line_items[0][price_data][product_data][description]"));
        // Whoever steps back on Stripe's page is at the same title again.
        Assert.EndsWith($"/marketplace?product={tip.Product}&resource={tip.Resource}&artifact=track", session.Field("cancel_url"));
        Assert.False((await service.PostJsonAsync(Access, request, HttpStatusCode.OK)).GetProperty("granted").GetBoolean());
        var path = $"{Market}/orders/{stub.Order}/support";
        const string message = "I need help with this payment.";
        await buyer.Client.PostJsonAsync(path, new { reason = "delivery", message }, HttpStatusCode.NotFound);
        await buyer.Client.PostJsonAsync(path, new { reason = "purchase", message = "short" }, HttpStatusCode.BadRequest);
        await buyer.Client.PostJsonAsync(path, new { reason = "purchase", message }, HttpStatusCode.Accepted);
        const string history = Market + "/purchases";
        var receipt = (await buyer.Client.GetJsonAsync(history)).EnumerateArray().Single();
        Assert.Equal("purchase", receipt.GetProperty("support").Str("reason"));
        Assert.Empty((await buyer.Client.GetJsonAsync(history + "?after=" + receipt.Str("receipt"))).EnumerateArray());
        var buyerData = (await buyer.Client.GetJsonAsync("/api/account/export")).GetProperty("marketplace");
        var report = buyerData.GetProperty("support").EnumerateArray().Single();
        Assert.Equal(message, report.Str("message"));
        Assert.False(report.TryGetProperty("ownerId", out _));
        var sellerData = (await creator.Client.GetJsonAsync("/api/account/export")).GetProperty("marketplace");
        Assert.Empty(sellerData.GetProperty("support").EnumerateArray());

        // A fully settled tip has no grant or remaining balance. Keep its open support case reachable.
        await db.ScalarAsync("""
            UPDATE market_orders SET closed=true;
            UPDATE market_payments SET review=false,pending=false,entitled=false,transferred=payable;
            UPDATE market_inbox SET processed_at=now() WHERE processed_at IS NULL
            """);
        await setup.Factory.WithScopeAsync(async services =>
        {
            var store = services.GetRequiredService<AccountsDbContext>();
            Assert.True(await MarketStore.HasOutstandingPurchasesAsync(store, ["ayrport"], false, default));
            Assert.False(await MarketStore.HasOutstandingPurchasesAsync(store, ["another"], false, default));
            var disabled = ActivatorUtilities.CreateInstance<InstanceBindings>(services,
                Options.Create(new MarketplaceOptions { Enabled = true }));
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => disabled.StartAsync(default));
            Assert.Contains("Keep creator support enabled", failure.Message);
            await db.ScalarAsync("UPDATE market_support_cases SET status='resolved',due_at=NULL,revision=revision+1");
            Assert.False(await MarketStore.HasOutstandingPurchasesAsync(store, [], true, default));
            return true;
        });
    }
    private static Task InspectCreatorOrders(BillingSetup setup) => setup.Factory.WithScopeAsync(async sp =>
    {
        await sp.GetRequiredService<MarketStore>().ScheduleRechecks(default);
        return true;
    });

    private static async Task<object> SelectCreatorOffer(HttpClient service, CommerceListingRequest work, TestUser buyer, Guid attempt)
    {
        var request = new CommerceQuoteRequest(work.Product, work.Resource, work.Version, buyer.Sub);
        var quote = await service.PostJsonAsync(Quote, request, HttpStatusCode.OK);
        var price = Assert.Single(quote.GetProperty("offers").EnumerateArray());
        return new
        {
            offer = price.Str("id"), revision = price.GetProperty("revision").GetInt32(),
            termsVersion = price.Str("termsVersion"), adult = true, country = "US", attempt
        };
    }

    [PostgresFact]
    public async Task CreatorListing_rechecks_current_roles_during_checkout_and_after_a_processed_check()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var service = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var creator = new TestUser(setup.Factory, "Applicant");
        await CreatorTest.Enroll(setup, creator);
        var team = (await creator.CreateTeamAsync("Publishers")).Str("id");
        var live = await PublishWork(setup, service, Work(team, creator.Sub));
        var buyer = new TestUser(setup.Factory, "Reader");
        var personal = await buyer.PersonalIdAsync();
        var sellerId = await creator.AccountIdAsync();
        var buyerId = await buyer.AccountIdAsync();
        var request = new CommerceQuoteRequest(live.Product, live.Resource, live.Version, buyer.Sub);
        var checkout = await SelectCreatorOffer(service, live, buyer, stub.Order);
        int revision = 0;
        Task Limit(string account, string workspace, string? role = null) => setup.Factory.WithScopeAsync(async sp =>
        {
            var database = sp.GetRequiredService<AccountsDbContext>();
            database.OperatorDecisions.Add(new OperatorDecision
            {
                Id = Guid.NewGuid(), Target = workspace, Scope = InstanceMembership.Scope(live.Product, account),
                Action = role == null ? "deny" : "allow", Profile = role, Actor = "operator", Reason = "Role changed",
                Revision = ++revision, CreatedAt = setup.Factory.Time.GetUtcNow().UtcDateTime.AddMinutes(1)
            });
            return await database.SaveChangesAsync();
        });

        // The operator limits the seller after the initial API check, while the payout provider answers.
        stub.BeforeResponse = call => call.Path.EndsWith("/external_accounts", StringComparison.Ordinal)
            ? Limit(sellerId, team, "member") : Task.CompletedTask;
        await buyer.Client.PostJsonAsync(Market + "/checkout", checkout, HttpStatusCode.Conflict);
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_orders"));
        Assert.Empty((await service.PostJsonAsync(Quote, request, HttpStatusCode.OK)).GetProperty("offers").EnumerateArray());
        await db.ScalarAsync("""UPDATE "OperatorDecisions" SET "ReplacedAt"=now() WHERE "ReplacedAt" IS NULL""");

        // A buyer loses admission while Checkout itself opens. Keep the mapping but withhold the URL.
        stub.BeforeResponse = call => call.Path == "/v1/checkout/sessions" ? Limit(buyerId, personal) : Task.CompletedTask;
        await buyer.Client.PostJsonAsync(Market + "/checkout", checkout, HttpStatusCode.Conflict);
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_orders WHERE session_id='cs_story'"));
        Assert.Empty((await service.PostJsonAsync(Quote, request, HttpStatusCode.OK)).GetProperty("offers").EnumerateArray());
        stub.BeforeResponse = null;
        await db.ScalarAsync("""UPDATE "OperatorDecisions" SET "ReplacedAt"=now() WHERE "ReplacedAt" IS NULL""");
        await InspectCreatorOrders(setup);
        Assert.True(await Process(setup));
        Assert.False(stub.Expired);

        await db.ScalarAsync("""UPDATE "Accounts" SET "EmailVerified"=false WHERE "Sub"='sub-applicant'""");
        Assert.Empty((await service.PostJsonAsync(Quote, request, HttpStatusCode.OK)).GetProperty("offers").EnumerateArray());
        await db.ScalarAsync("""UPDATE "Accounts" SET "EmailVerified"=true WHERE "Sub"='sub-applicant'""");
        await Limit(sellerId, team, "viewer");
        await db.ScalarAsync("UPDATE market_inbox SET processed_at=now()-interval '2 minutes' WHERE event_id LIKE 'close-listing-%'");
        await InspectCreatorOrders(setup);
        Assert.True(await Process(setup));
        Assert.True(stub.Expired);
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_orders WHERE closed"));
    }

    [PostgresFact]
    public async Task CreatorListing_recovers_only_the_frozen_checkout_inside_the_idempotency_window()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var service = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var creator = new TestUser(setup.Factory, "Applicant");
        await CreatorTest.Enroll(setup, creator);
        var live = await PublishWork(setup, service, Work(await creator.PersonalIdAsync(), creator.Sub));
        var buyer = new TestUser(setup.Factory, "Reader");
        await buyer.MeAsync();
        var checkout = await SelectCreatorOffer(service, live, buyer, stub.Order);
        stub.BeforeResponse = call => call.Path == "/v1/checkout/sessions"
            ? throw new HttpRequestException("Checkout response lost") : Task.CompletedTask;
        await buyer.Client.PostJsonAsync(Market + "/checkout", checkout, HttpStatusCode.BadGateway);
        stub.BeforeResponse = null;
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_orders WHERE session_id IS NULL"));
        await service.PostJsonAsync(Listings, live with { Action = "price", Amount = 2499 }, HttpStatusCode.OK);
        await InspectCreatorOrders(setup);
        Assert.False(await Process(setup));
        await db.ScalarAsync("UPDATE market_orders SET created_at=now()-interval '6 minutes'");
        await InspectCreatorOrders(setup);
        await InspectCreatorOrders(setup);
        Assert.True(await Process(setup));
        Assert.True(stub.Expired);
        var calls = stub.Calls.Where(c => c.Path == "/v1/checkout/sessions").ToList();
        Assert.Equal(2, calls.Count);
        Assert.Equal(calls[0], calls[1]);
        Assert.Equal("2000", calls[1].Field("line_items[0][price_data][unit_amount]"));
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_orders WHERE session_id='cs_story' AND closed"));
        Assert.False(await Process(setup));

        // A second recovery waited in the inbox until the safe retry deadline had passed.
        await db.ScalarAsync("""
            INSERT INTO market_orders(id,buyer,seller,product,resource,kind,offer,terms,created_at)
            SELECT gen_random_uuid(),buyer,seller,product,resource,kind,offer,terms,now()-interval '19 hours'
            FROM market_orders
            """);
        await InspectCreatorOrders(setup);
        await db.ScalarAsync("UPDATE market_orders SET created_at=now()-interval '21 hours' WHERE session_id IS NULL");
        Assert.True(await Process(setup));
        await InspectCreatorOrders(setup);
        Assert.False(await Process(setup));
        Assert.Equal(2, stub.Calls.Count(c => c.Path == "/v1/checkout/sessions"));
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='resolve-session'"));
    }
}
