using System.Net;
using Accounts.Application.Notifications;
using Accounts.Domain.Accounts;
using Accounts.Tests.TestSupport;

namespace Accounts.Tests.Database;

public partial class PostgresMarketplaceTests
{
    private static Task<long> RefundNotices(TemporaryDatabase db) => db.ScalarAsync("""
        SELECT count(*) FROM "NotificationEmails" WHERE "IdempotencyKey" LIKE 'marketplace:refund:%'
        """);

    [PostgresFact]
    public async Task Approval_waits_for_a_verified_refund_despite_a_failed_refresh_pending_updates_and_old_events()
    {
        await using var db = TemporaryDatabase.Create();
        var mail = new RecordingEmailSender();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(alone: true), Open = true, Mail = mail };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (_, buyer, _) = await PayCreator(setup, stub, client);
        await buyer.Client.PostJsonAsync($"{Market}/orders/{stub.Order}/refund-request", null, HttpStatusCode.Accepted);
        async Task<string> Status() => (await buyer.Client.GetJsonAsync(Market + "/purchases"))[0].Str("refund_status");
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        stub.BeforeResponse = c => c.Path == "/v1/charges/ch_story"
            ? throw new HttpRequestException("Charge read unavailable") : Task.CompletedTask;
        await Decide(service, "marketplace", "refund", "ch_story");
        stub.BeforeResponse = null;
        Assert.Equal("pending", await Status());
        Assert.Equal(0, await RefundNotices(db));

        stub.RefundStatus = "pending";
        await Changed(setup);
        Assert.Equal("pending", await Status());
        Assert.Equal(0, await RefundNotices(db));
        stub.RefundStatus = "succeeded";
        await Changed(setup);
        Assert.Equal("refunded", await Status());
        Assert.Equal(1, await RefundNotices(db));

        // A stale event's payload never overwrites a newer, verified charge.
        for (var i = 0; i < 2; i++)
            await setup.SendEventAsync("refund.updated",
                new { id = "re_story", charge = "ch_story", @object = "refund", status = "pending" }, "evt_late");
        Assert.True(await Process(setup));
        Assert.False(await Process(setup));
        Assert.Equal(1, await RefundNotices(db));
        Assert.Equal(0, await db.ScalarAsync("SELECT sum(cash)::bigint FROM market_journal"));
        // Mail retries independently. After outbox retention the payment marker still prevents a resend.
        mail.Failing.Add(buyer.Email);
        await setup.RunAsync(new SendNotificationEmailsCommand());
        Assert.DoesNotContain(mail.AppEmails, m => m.To == buyer.Email);
        mail.Failing.Clear();
        setup.Factory.Time.Advance(TimeSpan.FromMinutes(1));
        await setup.RunAsync(new SendNotificationEmailsCommand());
        Assert.Single(mail.AppEmails, m => m.To == buyer.Email);
        setup.Factory.Time.Advance(NotificationEmail.Retention + TimeSpan.FromMinutes(1));
        await setup.RunAsync(new SendNotificationEmailsCommand());
        Assert.Equal(0, await RefundNotices(db));
        await Changed(setup);
        Assert.Equal(0, await RefundNotices(db));
        Assert.Single(stub.Calls, c => c is { Path: "/v1/refunds", Body.Length: > 0 });
    }

    [PostgresFact]
    public Task A_lost_refund_response_and_failed_outbox_write_recover_by_reading_the_charge_only() =>
        LostRefundResponse("overlap");

    [PostgresFact]
    public Task A_lost_refund_response_releases_a_delivery_hold_after_confirmed_full_settlement() =>
        LostRefundResponse("delivery");

    private static async Task LostRefundResponse(string hold)
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub();
        await using var setup = stub.Start(db);
        var buyer = await Purchase(setup, stub);
        await Pay(setup, stub);
        await SettleNow(setup, db);
        await buyer.Client.PostJsonAsync($"{Market}/orders/{stub.Order}/refund-request", null, HttpStatusCode.Accepted);
        await db.ScalarAsync($"UPDATE market_payments SET review=true,hold='{hold}',review_since=now()");
        var admin = new TestUser(setup.Factory, "Operator");
        var revision = (await HeldPayment(admin)).GetProperty("payment").GetProperty("revision").GetInt32();
        var decision = new { revision, reason = "Bought twice" };
        stub.RefuseMoney = "charge_disputed";
        await admin.Client.PostJsonAsync(Held + "/refund", decision, HttpStatusCode.Conflict);
        Assert.Equal(0, await RefundNotices(db));
        stub.RefuseMoney = null;
        stub.DropRefundResponse = true;
        await admin.Client.PostJsonAsync(Held + "/refund", decision, HttpStatusCode.BadGateway);
        Assert.Equal("pending", (await buyer.Client.GetJsonAsync(Market + "/purchases"))[0].Str("refund_status"));
        Assert.Equal(0, await RefundNotices(db));
        Assert.Equal("pending", (await HeldPayment(admin)).GetProperty("payment").Str("reason"));
        foreach (var action in new[] { "refund", "release" })
            Assert.Equal("payment-pending",
                (await admin.Client.PostJsonAsync(Held + "/" + action, decision, HttpStatusCode.Conflict)).Code());
        await admin.Client.PostJsonAsync($"{Market}/operator/refund-requests/ch_story/resolve",
            new { decision.reason }, HttpStatusCode.NotFound);
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_audit WHERE action='resolve-refund'"));

        await db.ScalarAsync("""
            ALTER TABLE "NotificationEmails" ADD CONSTRAINT test_mail_failure CHECK ("IdempotencyKey" NOT LIKE 'marketplace:refund:%')
            """);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Changed(setup));
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE refunded=0 AND refund_notice IS NULL"));
        Assert.Equal(2000, await db.ScalarAsync("SELECT sum(cash)::bigint FROM market_journal WHERE reference LIKE 'state:%'"));
        await db.ScalarAsync("""ALTER TABLE "NotificationEmails" DROP CONSTRAINT test_mail_failure""");
        await Changed(setup);
        await Changed(setup);
        Assert.Equal(1, await RefundNotices(db));
        Assert.Equal(1, await db.ScalarAsync("""
            SELECT count(*) FROM market_payments p JOIN market_orders o ON o.id=p.order_id
              WHERE o.closed AND NOT p.review AND p.hold IS NULL AND NOT p.refund_uncertain
            """));
        await SettleNow(setup, db);
        await SettleNow(setup, db, expected: false);
        await Balanced(db, 0);
        Assert.Single(stub.Calls, c => c is { Path: "/v1/transfers/tr_story/reversals", Body.Length: > 0 });
        Assert.Equal(0, await db.ScalarAsync("SELECT sum(cash)::bigint FROM market_journal"));
        Assert.Equal(2, stub.Calls.Count(c => c is { Path: "/v1/refunds", Body.Length: > 0 }));
        Assert.Equal(2000, stub.Refunded);
    }

    [PostgresFact]
    public async Task A_reversal_cancels_a_confirmation_already_loaded_in_the_delivery_batch()
    {
        await using var db = TemporaryDatabase.Create();
        var mail = new RecordingEmailSender();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(alone: true), Open = true, Mail = mail };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (_, buyer, _) = await PayCreator(setup, stub, client);
        stub.Refunded = 2000;
        await Changed(setup);
        Assert.Equal(1, await RefundNotices(db));

        // The worker loads both seller messages and the later buyer notice in the same batch.
        mail.BeforeAppSend = async () =>
        {
            mail.BeforeAppSend = null;
            stub.RefundStatus = "failed";
            await Changed(setup);
        };
        Assert.Equal(3, await setup.RunAsync(new SendNotificationEmailsCommand()));
        Assert.DoesNotContain(mail.AppEmails, m => m.To == buyer.Email);
        Assert.Equal(1, await setup.RunAsync(new SendNotificationEmailsCommand()));
        var correction = Assert.Single(mail.AppEmails, m => m.To == buyer.Email);
        Assert.Contains("reversed", correction.Content.Intro!);
        Assert.Equal(0, await setup.RunAsync(new SendNotificationEmailsCommand()));
    }
}
