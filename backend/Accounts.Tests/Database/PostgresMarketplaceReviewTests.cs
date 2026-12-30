using System.Net;
using System.Text.Json;
using Accounts.Application.Billing;
using Accounts.Application.Common;
using Accounts.Infrastructure.Commerce;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Database;

/// <summary>Held payments: what holds one, what an operator can decide, and that money moves only as decided.</summary>
public partial class PostgresMarketplaceTests
{
    private const string Held = Market + "/operator/payments/ch_story";

    private static async Task<JsonElement[]> Queue(TestUser admin) =>
        (await admin.Client.GetJsonAsync(Market + "/operator")).GetProperty("queue").EnumerateArray().ToArray();

    private static async Task<JsonElement> HeldPayment(TestUser admin) =>
        (await Queue(admin)).Single(q => q.Str("kind") == "payment");

    private static async Task SettleNow(BillingSetup setup, TemporaryDatabase db, bool expected = true)
    {
        await db.ScalarAsync("UPDATE market_payments SET release_at=now()-interval '1 hour',retry_at=now()");
        (await Settle(setup)).Should().Be(expected);
    }

    private static async Task Changed(BillingSetup setup)
    {
        await setup.SendEventAsync("charge.refunded", new { id = "ch_story", @object = "charge" });
        (await Process(setup)).Should().BeTrue();
    }

    private static async Task Balanced(TemporaryDatabase db, long transferred, long writtenOff = 0)
    {
        (await db.ScalarAsync("SELECT transferred FROM market_payments WHERE charge='ch_story'")).Should().Be(transferred);
        (await db.ScalarAsync("SELECT written_off FROM market_payments WHERE charge='ch_story'")).Should().Be(writtenOff);
        (await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE review OR payable<>transferred+written_off")).Should().Be(0);
        (await db.ScalarAsync("SELECT sum(seller) FROM market_journal WHERE charge='ch_story'")).Should().Be(0);
    }

    [PostgresFact]
    public async Task A_share_taken_back_for_a_refund_that_failed_is_sent_again_only_when_an_operator_releases_it()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        await Purchase(setup, stub);
        await Pay(setup, stub);
        await SettleNow(setup, db);
        stub.Refunded = 2000;
        await Changed(setup);
        await SettleNow(setup, db);
        await Balanced(db, 0);
        stub.Refunded = 0;
        await Changed(setup);
        (await HeldPayment(new TestUser(setup.Factory, "Operator"))).Str("reference").Should().Be("ch_story");
        await SettleNow(setup, db, expected: false);
        stub.Calls.Count(c => c.Path == "/v1/transfers").Should().Be(1, "the charge can't fund a second transfer");

        var admin = new TestUser(setup.Factory, "Operator");
        var held = await HeldPayment(admin);
        held.Str("reference").Should().Be("ch_story");
        var payment = held.GetProperty("payment");
        (payment.Str("reason"), payment.Str("label"), payment.Str("currency")).Should().Be(("recovery", "Story", "usd"));
        (payment.GetProperty("gross").GetInt64(), payment.GetProperty("creatorShare").GetInt64(),
            payment.GetProperty("transferred").GetInt64()).Should().Be((2000, 1800, 0));
        var revision = payment.GetProperty("revision").GetInt32();
        var decision = new { revision, reason = " The refund failed at the bank. " };

        var refused = await new TestUser(setup.Factory, "Creator").Client.PostJsonAsync(Held + "/release", decision, HttpStatusCode.Forbidden);
        refused.Code().Should().Be("operator-required");
        using var stale = admin.SignedInAt(setup.Factory.Time.GetUtcNow().AddMinutes(-20));
        (await stale.PostJsonAsync(Held + "/release", decision, HttpStatusCode.Forbidden)).Code().Should().Be("sign-in-needed");
        foreach (var reason in new[] { " ", new string('x', 501) })
            (await admin.Client.PostJsonAsync(Held + "/release", new { revision, reason }, HttpStatusCode.BadRequest))
                .Code().Should().Be("validation");
        (await admin.Client.PostJsonAsync(Held + "/release", new { revision = revision - 1, decision.reason }, HttpStatusCode.Conflict))
            .Code().Should().Be("payment-changed");

        await admin.Client.PostJsonAsync(Held + "/release", decision, HttpStatusCode.NoContent);
        (await admin.Client.PostJsonAsync(Held + "/release", decision, HttpStatusCode.NotFound)).Code().Should().Be("payment-not-held");
        (await Queue(admin)).Should().BeEmpty();
        await SettleNow(setup, db);
        var sent = stub.Calls.Where(c => c.Path == "/v1/transfers").ToArray();
        sent.Should().HaveCount(2);
        sent[1].Key.Should().NotBe(sent[0].Key);
        (sent[1].Field("amount"), sent[1].Field("source_transaction")).Should().Be(("1800", ""), "it comes from the operator's balance");
        await Balanced(db, 1800);
        await Changed(setup);
        await SettleNow(setup, db, expected: false);
        await Balanced(db, 1800);
        (await db.ScalarAsync("""
            SELECT count(*) FROM market_audit WHERE action='release-payment' AND reference='ch_story'
              AND note='The refund failed at the bank.'
            """)).Should().Be(1);
    }

    [PostgresFact]
    public async Task An_operator_refunds_a_held_payment_once_and_the_creator_returns_the_share()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        await Purchase(setup, stub);
        await Pay(setup, stub);
        await SettleNow(setup, db);
        await db.ScalarAsync("UPDATE market_payments SET review=true,hold='overlap',review_since=now()");
        var admin = new TestUser(setup.Factory, "Operator");
        var decision = new
        {
            revision = (await HeldPayment(admin)).GetProperty("payment").GetProperty("revision").GetInt32(),
            reason = "Bought twice"
        };

        stub.RefuseMoney = "charge_disputed";
        var refused = await admin.Client.PostJsonAsync(Held + "/refund", decision, HttpStatusCode.Conflict);
        refused.Code().Should().Be("refund-refused");
        refused.Str("detail").Should().Contain("charge_disputed");
        stub.RefuseMoney = null;
        stub.Unreachable = true;
        (await admin.Client.PostJsonAsync(Held + "/refund", decision, HttpStatusCode.BadGateway)).Code().Should().Be("billing-unavailable");
        stub.Unreachable = false;
        (await Granted(setup)).Should().BeTrue();
        (await HeldPayment(admin)).GetProperty("payment").Str("reason").Should().Be("overlap");

        await admin.Client.PostJsonAsync(Held + "/refund", decision, HttpStatusCode.NoContent);
        (await admin.Client.PostJsonAsync(Held + "/refund", decision, HttpStatusCode.NotFound)).Code().Should().Be("payment-not-held");
        var refunds = stub.Calls.Where(c => c.Path == "/v1/refunds" && c.Body.Length > 0).ToArray();
        refunds.Select(r => r.Key).Distinct().Should().ContainSingle("a repeated decision is the same refund to Stripe");
        refunds[^1].Field("amount").Should().Be("2000");
        (await Granted(setup)).Should().BeFalse();
        await SettleNow(setup, db);
        await Balanced(db, 0);
        (await db.ScalarAsync("SELECT count(*) FROM market_orders WHERE closed")).Should().Be(1);
        (await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='refund-payment' AND note='Bought twice'")).Should().Be(1);
    }

    [PostgresFact]
    public async Task A_transfer_Stripe_refuses_is_forgotten_and_held_until_it_is_released()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        await Purchase(setup, stub);
        await Pay(setup, stub);
        stub.RefuseMoney = "account_closed";
        await SettleNow(setup, db);
        (await db.ScalarAsync("SELECT count(*) FROM market_moves")).Should().Be(0);
        (await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE note='refused: account_closed'")).Should().Be(1);
        await SettleNow(setup, db, expected: false);
        (await Granted(setup)).Should().BeTrue("the buyer paid");

        stub.RefuseMoney = null;
        var admin = new TestUser(setup.Factory, "Operator");
        var payment = (await HeldPayment(admin)).GetProperty("payment");
        payment.Str("reason").Should().Be("refused");
        await admin.Client.PostJsonAsync(Held + "/release",
            new { revision = payment.GetProperty("revision").GetInt32(), reason = "Account opened again" }, HttpStatusCode.NoContent);
        await SettleNow(setup, db);
        var attempts = stub.Calls.Where(c => c.Path == "/v1/transfers").ToArray();
        attempts.Select(a => a.Key).Distinct().Should().HaveCount(2, "Stripe would repeat its refusal for the same key");
        attempts[1].Field("source_transaction").Should().Be("ch_story");
        await Balanced(db, 1800);
    }

    [PostgresFact]
    public async Task A_share_too_small_to_send_is_written_off_when_released()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { Settled = 1, Refunded = 1500 };
        await using var setup = stub.Start(db);
        await Purchase(setup, stub);
        await Pay(setup, stub);
        await SettleNow(setup, db);
        var admin = new TestUser(setup.Factory, "Operator");
        var payment = (await HeldPayment(admin)).GetProperty("payment");
        payment.Str("reason").Should().Be("rounding");
        await admin.Client.PostJsonAsync(Held + "/release",
            new { revision = payment.GetProperty("revision").GetInt32(), reason = "Less than a cent" }, HttpStatusCode.NoContent);
        await SettleNow(setup, db);
        await SettleNow(setup, db, expected: false);
        stub.Calls.Should().NotContain(c => c.Path == "/v1/transfers");
        await Balanced(db, 0, writtenOff: 450);
        (await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='write-off' AND note='450 usd'")).Should().Be(1);

        stub.Refunded = 2000;
        await Changed(setup);
        await SettleNow(setup, db);
        await SettleNow(setup, db, expected: false);
        await Balanced(db, 0);
        (await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='undo-write-off'")).Should().Be(1);
        (await db.ScalarAsync("SELECT sum(operator_fee) FROM market_journal")).Should().Be(0);
    }

    [PostgresFact]
    public async Task Two_payments_for_the_same_thing_stay_held_until_each_is_decided()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        await Purchase(setup, stub);
        await Pay(setup, stub);
        await db.ScalarAsync("""
            WITH twin AS (
              INSERT INTO market_orders(id,buyer,seller,product,resource,kind,offer,terms,closed)
              SELECT gen_random_uuid(),buyer,seller,product,resource,kind,offer,terms,true FROM market_orders RETURNING id)
            INSERT INTO market_payments(charge,order_id,currency,gross,tax,refunded,disputed,payable,paid_at,release_at,review,entitled,balance_id)
            SELECT 'ch_twin',twin.id,currency,gross,tax,refunded,disputed,payable,paid_at,release_at,false,true,'txn_twin'
            FROM market_payments CROSS JOIN twin
            """);
        await Changed(setup);
        var admin = new TestUser(setup.Factory, "Operator");
        var queue = await Queue(admin);
        queue.Select(q => (q.Str("reference"), q.GetProperty("payment").Str("reason")))
            .Should().BeEquivalentTo([("ch_story", "overlap"), ("ch_twin", "overlap")]);
        await Changed(setup);
        (await Queue(admin)).Should().HaveCount(2);

        var payment = queue.Single(q => q.Str("reference") == "ch_story").GetProperty("payment");
        await admin.Client.PostJsonAsync(Held + "/release",
            new { revision = payment.GetProperty("revision").GetInt32() + 1, reason = "Keep this one" }, HttpStatusCode.NoContent);
        await Changed(setup);
        (await HeldPayment(admin)).Str("reference").Should().Be("ch_twin", "a decision isn't asked for twice");
    }

    [PostgresFact]
    public async Task An_uncertain_transfer_is_looked_up_in_Stripe_and_confirmed_or_forgotten()
    {
        foreach (var happened in new[] { true, false })
        {
            await using var db = TemporaryDatabase.Create();
            using var stub = new MarketplaceStub { DropTransferResponse = happened, LoseTransfer = !happened };
            await using var setup = stub.Start(db);
            await Purchase(setup, stub);
            await Pay(setup, stub);
            await db.ScalarAsync("UPDATE market_payments SET release_at=now()");
            await Assert.ThrowsAsync<BillingProviderException>(() => Settle(setup));
            var id = Guid.Parse(stub.Calls.Single(c => c.Path == "/v1/transfers").Field("metadata[operation]"));
            var check = $"{Market}/operator/moves/{id}/check";
            var admin = new TestUser(setup.Factory, "Operator");
            await admin.Client.PostJsonAsync(check, null, HttpStatusCode.NotFound);
            await db.ScalarAsync("UPDATE market_moves SET created_at=now()-interval '21 hours'");
            await setup.Factory.WithScopeAsync(sp => sp.GetRequiredService<MarketStore>().FlagUncertain(CancellationToken.None));
            (await admin.Client.PostJsonAsync(check, null, HttpStatusCode.Conflict)).Code().Should().Be("transfer-pending");
            await db.ScalarAsync("UPDATE market_moves SET retry_at=now()");
            (await Queue(admin)).Single().Str("kind").Should().Be("movement");

            (await admin.Client.PostJsonAsync(check, null, HttpStatusCode.OK)).GetProperty("found").GetBoolean().Should().Be(happened);
            if (!happened)
            {
                var payment = (await HeldPayment(admin)).GetProperty("payment");
                payment.Str("reason").Should().Be("refused");
                await admin.Client.PostJsonAsync(Held + "/release",
                    new { revision = payment.GetProperty("revision").GetInt32(), reason = "Never sent" }, HttpStatusCode.NoContent);
                await SettleNow(setup, db);
            }
            await Balanced(db, 1800);
            (await Queue(admin)).Should().BeEmpty();
            stub.Calls.Count(c => c.Path == "/v1/transfers" && c.Body.Length > 0).Should().Be(happened ? 1 : 2);
        }
    }

    [PostgresFact]
    public async Task Stripe_outages_and_foreign_answers_are_a_502_with_a_code()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        var creator = new TestUser(setup.Factory, "Creator");
        stub.Live = true;
        (await creator.Client.PostJsonAsync(Market + "/enroll", new { country = "US" }, HttpStatusCode.BadGateway))
            .Code().Should().Be("billing-unavailable", "an account of the other mode isn't ours");
        stub.Live = false;
        await creator.Client.PostJsonAsync(Market + "/enroll", new { country = "US" }, HttpStatusCode.OK);
        stub.Unreachable = true;
        (await creator.Client.PostJsonAsync(Market + "/session", null, HttpStatusCode.BadGateway)).Code().Should().Be("billing-unavailable");
    }

    [PostgresFact]
    public async Task The_metrics_count_what_waits_and_what_only_an_operator_can_settle()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        await Purchase(setup, stub);
        await Pay(setup, stub);
        await db.ScalarAsync("""
            UPDATE market_payments SET review=true,hold='overlap',review_since='2026-10-01T00:00:00Z';
            INSERT INTO market_inbox(event_id,order_id,attempts,received_at)
              SELECT 'evt_'||n,id,n,'2026-10-02T00:00:00Z' FROM market_orders CROSS JOIN (VALUES (0),(3),(20)) v(n);
            INSERT INTO market_moves(id,charge,amount,review) VALUES(gen_random_uuid(),'ch_story',1800,true)
            """);
        var backlog = (await setup.Factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new GetOutboxBacklogQuery())))
            .Where(b => b.Outbox.StartsWith("marketplace_", StringComparison.Ordinal));
        backlog.Should().BeEquivalentTo([
            new OutboxBacklog("marketplace_events", 2, new DateTime(2026, 10, 2, 0, 0, 0, DateTimeKind.Utc), 1, 1),
            new OutboxBacklog("marketplace_transfers", 0, null, null, 1),
            new OutboxBacklog("marketplace_reviews", 1, new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc), null, null)
        ]);
    }

    [PostgresFact]
    public async Task The_data_export_has_a_persons_purchases_sales_and_payouts_and_never_the_other_party()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        var buyer = await Purchase(setup, stub);
        await Pay(setup, stub);
        await SettleNow(setup, db);
        await buyer.Client.PostJsonAsync($"{Market}/orders/{stub.Order}/refund-request", null, HttpStatusCode.Accepted);
        var creator = new TestUser(setup.Factory, "Creator");
        await creator.Client.GetJsonAsync(Market + "/payouts");

        var bought = (await buyer.Client.GetJsonAsync("/api/account/export")).GetProperty("marketplace");
        bought.GetProperty("creator").ValueKind.Should().Be(JsonValueKind.Null);
        bought.GetProperty("payouts").GetArrayLength().Should().Be(0);
        var order = bought.GetProperty("orders").EnumerateArray().Single();
        (order.Str("id"), order.Str("role"), order.Str("label"), order.Str("currency"), order.GetProperty("gross").GetInt64())
            .Should().Be((stub.Order.ToString(), "buyer", "Story", "usd", 2000));
        order.Str("refundRequestedAt").Should().NotBeEmpty();
        order.TryGetProperty("creatorShare", out _).Should().BeFalse("what the creator earns isn't the buyer's data");

        var sold = (await creator.Client.GetJsonAsync("/api/account/export")).GetProperty("marketplace");
        (sold.GetProperty("creator").Str("country"), sold.GetProperty("creator").Str("stripeAccount")).Should().Be(("US", "acct_creator"));
        var sale = sold.GetProperty("orders").EnumerateArray().Single();
        (sale.Str("role"), sale.GetProperty("creatorShare").GetInt64(), sale.GetProperty("transferred").GetInt64())
            .Should().Be(("creator", 1800, 1800));
        sale.TryGetProperty("refundRequestedAt", out _).Should().BeFalse();
        sold.GetProperty("payouts").EnumerateArray().Single().Str("status").Should().Be("paid");
        sold.GetRawText().Should().NotContain(await buyer.AccountIdAsync()).And.NotContain(buyer.Sub);
        bought.GetRawText().Should().NotContain(await creator.AccountIdAsync()).And.NotContain(creator.Sub);

        var other = (await new TestUser(setup.Factory, "Other").Client.GetJsonAsync("/api/account/export")).GetProperty("marketplace");
        other.GetProperty("orders").GetArrayLength().Should().Be(0);

        // Resource ownership is included with every listing revision.
        // Permits last 15 minutes, and the audit log's requests are the orders' refundRequestedAt; the rest is an operator's.
        // A support case names the staff member who has it. The buyer gets its history with the order.
        (await db.ScalarAsync("""
            SELECT count(DISTINCT table_name) FROM information_schema.columns WHERE table_name LIKE 'market\_%'
              AND column_name IN ('owner_id','buyer','seller','subject','actor','account_id','email')
              AND table_name NOT IN ('market_sellers','market_orders','market_payouts','market_permits','market_audit','market_journal',
                'market_seller_applications','market_seller_consents','market_resources','market_listings','market_quotes',
                'market_support_cases','market_support_history')
            """)).Should().Be(0, "a new marketplace table about a person belongs in the export");
    }
}
