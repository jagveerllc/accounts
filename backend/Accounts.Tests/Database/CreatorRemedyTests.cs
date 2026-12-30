using System.Net;
using System.Text.Json;
using Accounts.Application.Administration;
using Accounts.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Accounts.Tests.Database;

public partial class PostgresMarketplaceTests
{
    [PostgresFact]
    public async Task A_buyers_question_stays_private_and_needs_a_new_team_when_they_disagree()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (seller, buyer, _) = await PayCreator(setup, stub, client);
        var path = $"{Market}/orders/{stub.Order}/support";
        var request = new { reason = "delivery", message = "The story stopped opening.".PadRight(400, 'a'), revision = 0 };
        var appeal = new { reason = "appeal", message = "The last chapter is still missing.".PadRight(500, 'b'), revision = 2 };
        var decision = "Your story is available again.\nOpen it from Purchases.".PadRight(200, 'c');
        var update = "We are checking the chapter.".PadRight(200, 'd');
        await seller.Client.PostJsonAsync(path, request, HttpStatusCode.NotFound);
        await buyer.Client.PostJsonAsync(path, request, HttpStatusCode.Accepted);
        await buyer.Client.PostJsonAsync(path, request, HttpStatusCode.Conflict);
        await new TestUser(setup.Factory, "support").MeAsync();
        await new TestUser(setup.Factory, "appeals").MeAsync();
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        async Task<AdminItem[]> Cases(string actor) => (await service.ListAsync(actor, "marketplace", stub.Order.ToString())).Items;
        async Task Hidden(string actor)
        {
            // Whoever has a part in it sees the payment, and nothing that was written about it.
            Assert.All(await Cases(actor), i => Assert.Empty(i.Actions));
            Assert.All(await Cases(actor), i => Assert.Equal(("", "", "", ""),
                (i.Values["message"], i.Values["happened"], i.Values["details"], i.Values["reason"])));
        }
        async Task<JsonElement> Receipt() =>
            (await buyer.Client.GetJsonAsync(Market + "/purchases")).EnumerateArray().Single().GetProperty("support");
        async Task<JsonElement> Statement() =>
            (await seller.Client.GetJsonAsync(Market)).GetProperty("sales").EnumerateArray().Single();

        async Task Decide(string proposer, string reviewer, string action, string answer)
        {
            var row = (await Cases(proposer)).Single(i => i.Actions.Contains(action));
            var proposal = new AdminChange(row.Id, row.Revision, "Private investigation", Guid.NewGuid(),
                new() { ["message"] = answer });
            Assert.Equal(HttpStatusCode.Forbidden,
                (await service.SendAsync(buyer.Sub, "marketplace." + action, proposal)).StatusCode);
            (await service.SendAsync(proposer, "marketplace." + action, proposal)).EnsureSuccessStatusCode();
            await Hidden(seller.Sub);
            await Hidden(buyer.Sub);
            var review = (await Cases(reviewer)).Single(i => i.Actions.Contains("approve"));
            Assert.StartsWith(answer, review.Values["details"]);
            Assert.Contains("The buyer wrote: " + request.message, review.Values["happened"]);
            Assert.InRange(review.Values["happened"].Length, 1, 2000);
            var approval = new AdminChange(review.Id, review.Revision, "Checked independently", Guid.NewGuid());
            Assert.Equal(HttpStatusCode.Forbidden,
                (await service.SendAsync(proposer, "marketplace.approve", approval)).StatusCode);
            Assert.Equal(proposer == "sub-support" ? appeal.message : request.message, review.Values["message"]);
            if (proposer == "sub-support")
            {
                Assert.Contains("Answer: " + decision, review.Values["happened"]);
                if (action == "close") Assert.Contains("Answer: " + update, review.Values["happened"]);
                foreach (var prior in new[] { "sub-operator", "sub-finance" })
                {
                    await Hidden(prior);
                    Assert.Equal(HttpStatusCode.Forbidden,
                        (await service.SendAsync(prior, "marketplace.approve", approval)).StatusCode);
                }
            }
            for (var attempt = 0; attempt < 2; attempt++)
                (await service.SendAsync(reviewer, "marketplace.approve", approval)).EnsureSuccessStatusCode();
            var receipt = await Receipt();
            Assert.Equal(answer, receipt.Str("response"));
            Assert.DoesNotContain("Private investigation", receipt.GetRawText());
            Assert.False(receipt.TryGetProperty("responder", out _));
        }

        await Decide("sub-operator", "sub-finance", "close", decision);
        Assert.Equal("resolved", (await Receipt()).Str("status"));
        Assert.Equal(JsonValueKind.Null, (await Statement()).GetProperty("support").ValueKind);
        await buyer.Client.PostJsonAsync(path, appeal, HttpStatusCode.Accepted);
        Assert.Equal("open", (await Statement()).Str("support_notice"));
        await Decide("sub-support", "sub-appeals", "reply", update);
        Assert.Equal("escalated", (await Receipt()).Str("status"));
        await Decide("sub-support", "sub-appeals", "close", "The chapter is restored.");
        Assert.Equal("final", (await Receipt()).Str("status"));
        Assert.Equal("closed", (await Statement()).Str("support_notice"));
        await buyer.Client.PostJsonAsync(path, new { appeal.reason, appeal.message, revision = 5 }, HttpStatusCode.Conflict);
        Assert.Equal(5, await db.ScalarAsync("SELECT count(*) FROM market_support_history"));
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_support_cases WHERE due_at IS NULL AND responder<>approver"));
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_moves"));

        // One row for each decision, and one more for each request that a second person approved.
        Assert.Equal(6, await db.ScalarAsync("SELECT count(*) FROM \"StaffDecisions\" WHERE \"Resource\"='marketplace'"));
        Assert.Equal("Paid", Assert.Single(await Cases("sub-operator"), i => Kind(i) == "payment").Values["state"]);

        // Something new about the payment is no question of the buyer's, so it doesn't touch their case.
        await db.ScalarAsync("UPDATE market_payments SET review=true,hold='recovery',revision=revision+1");
        Assert.Equal(["refund", "release"], Assert.Single(await Cases("sub-finance"), i => Kind(i) == "payment").Actions);
        Assert.Equal("final", (await Receipt()).Str("status"));
    }

    [PostgresFact]
    public async Task One_operator_runs_the_marketplace_alone_with_their_own_works_too()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(alone: true), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var lead = new TestUser(setup.Factory, "operator");
        await lead.MeAsync();
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync(lead.Sub);
        async Task<AdminItem> Find(string resource, string target, string action) =>
            (await service.ListAsync(lead.Sub, resource, target)).Items.Single(i => i.Actions.Contains(action));
        async Task Decide(string resource, string target, string action, string? answer = null)
        {
            var row = await Find(resource, target, action);
            var decision = new AdminChange(row.Id, row.Revision, "", Guid.NewGuid(), answer == null ? null : new() { ["response"] = answer });
            var receipt = await service.SendAsync(lead.Sub, $"{resource}.{action}", decision);
            receipt.EnsureSuccessStatusCode();
            // It is applied at once, and a repeated request finds what came of the first.
            Assert.DoesNotContain((await service.ListAsync(lead.Sub, resource, target)).Items, i => i.Actions.Contains(action));
            var again = await service.SendAsync(lead.Sub, $"{resource}.{action}", decision);
            again.EnsureSuccessStatusCode();
            Assert.Equal(await receipt.Content.ReadAsStringAsync(), await again.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Conflict,
                (await service.SendAsync(lead.Sub, $"{resource}.{action}", decision with { Reason = "Another" })).StatusCode);
        }

        foreach (var seller in new[] { new TestUser(setup.Factory, "Applicant"), lead })
        {
            stub.Seller = seller == lead ? "acct_lead" : "acct_creator";
            await seller.Client.PostJsonAsync(Market + "/apply", CreatorTest.Application(), HttpStatusCode.OK);
            await Decide("creators", await seller.AccountIdAsync(), "admit");
            await seller.Client.PostJsonAsync(Market + "/enroll", new { country = "US" }, HttpStatusCode.OK);
            var work = Work(await seller.PersonalIdAsync(), seller.Sub) with { Resource = "game-" + seller.Sub };
            await client.PostJsonAsync(Listings, work, HttpStatusCode.OK);
            await Decide("creators", work.Resource, "accept");
            Assert.Equal("active", (await client.PostJsonAsync(Listings + "/status", work, HttpStatusCode.OK)).Str("state"));
        }

        Assert.True(Options(alone: true, live: false).Valid());
        Assert.True(Options(alone: false, live: true).Valid());
        Assert.True(Options(alone: true, live: true).Valid());
        AdministrationOptions Options(bool alone, bool live) => new()
        {
            Enabled = true, ManageMarketplace = true, SoleOperator = alone,
            SigningKey = CreatorTest.Settings()["Administration:SigningKey"]!,
            Grants = [new() { Subject = lead.Sub, Permissions = ["marketplace.read"] }],
            LiveMarketplace = live ? new()
            {
                InstallationId = "example", PlatformAccount = "acct_example", ApprovalId = "approval-1", Actions = ["refund"]
            } : null
        };
    }

    [PostgresFact]
    public async Task One_operator_answers_an_appeal_against_their_own_decision()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (_, buyer, _) = await PayCreator(setup, stub, client);
        var path = $"{Market}/orders/{stub.Order}/support";
        await buyer.Client.PostJsonAsync(path, new { reason = "delivery", message = "It stopped opening.", revision = 0 }, HttpStatusCode.Accepted);
        // Whoever decided first is alone from now on.
        setup.Factory.Services.GetRequiredService<IOptions<AdministrationOptions>>().Value.SoleOperator = true;
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        Task Answer(string message) => Decide(service, "marketplace", "close", stub.Order.ToString(), new() { ["message"] = message });
        await Answer("It is available again.");
        await buyer.Client.PostJsonAsync(path, new { reason = "appeal", message = "A chapter is missing.", revision = 2 }, HttpStatusCode.Accepted);
        await Answer("The chapter is restored.");
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_support_cases WHERE status='final' AND responder=approver"));
    }

    [PostgresFact]
    public async Task A_refund_request_is_one_entry_that_closes_with_the_refund_and_says_what_happened()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(alone: true), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (_, buyer, _) = await PayCreator(setup, stub, client);
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        async Task<AdminItem[]> Waiting() => (await service.ListAsync("sub-operator", "marketplace", view: "records")).Items;
        async Task<AdminItem> Paid() => Assert.Single((await service.ListAsync("sub-operator", "marketplace", view: "payments")).Items);
        Assert.Empty(await Waiting());
        Assert.Equal(("A winter tale", "Paid", "$20.00"), ((await Paid()).Values["name"], (await Paid()).Values["state"], (await Paid()).Values["amount"]));
        Assert.Empty((await Paid()).Actions);

        await buyer.Client.PostJsonAsync($"{Market}/orders/{stub.Order}/refund-request", null, HttpStatusCode.Accepted);
        var asked = Assert.Single(await Waiting());
        Assert.Equal("Refund asked for in time", asked.Values["state"]);
        Assert.Equal("refund", Assert.Single(asked.Actions));
        Assert.EndsWith("Z", asked.Values["due"]);
        // The buyer also writes, about the same order.
        await buyer.Client.PostJsonAsync($"{Market}/orders/{stub.Order}/support",
            new { reason = "purchase", message = "I bought it twice by mistake.", revision = 0 }, HttpStatusCode.Accepted);
        asked = Assert.Single(await Waiting());
        Assert.Equal(["refund", "reply"], asked.Actions);
        Assert.Equal("I bought it twice by mistake.", asked.Values["message"]);
        await Decide(service, "marketplace", "refund", "ch_story");

        Assert.Empty(await Waiting());
        var done = await Paid();
        Assert.Equal(("Refunded", "$20.00, $20.00 refunded"), (done.Values["state"], done.Values["amount"]));
        Assert.Empty(done.Actions);
        Assert.Equal(["$20.00 paid", "The buyer asked for a refund", "The buyer wrote: I bought it twice by mistake.",
                "Refund sent to Stripe: Checked", "$20.00 went back to the buyer", "Answer: Your payment was refunded in full."],
            done.Values["happened"].Split('\n').Select(line => line[21..]));
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM \"StaffDecisions\" WHERE \"Resource\"='marketplace' AND \"Stage\"='confirmed'"));
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM \"StaffDecisions\" WHERE \"Resource\"='marketplace'"));
        Assert.Equal("resolved", (await buyer.Client.GetJsonAsync(Market + "/purchases")).EnumerateArray().Single().GetProperty("support").Str("status"));
    }

    [PostgresFact]
    public async Task A_declined_refund_tells_the_buyer_and_lets_the_payment_continue()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(alone: true), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (_, buyer, _) = await PayCreator(setup, stub, client);
        var path = $"{Market}/orders/{stub.Order}";
        await db.ScalarAsync("UPDATE market_payments SET paid_at=now()-interval '15 days'");
        await buyer.Client.PostJsonAsync(path + "/refund-request", null, HttpStatusCode.Accepted);
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        await Decide(service, "marketplace", "resolve", "ch_story", new() { ["message"] = "You played it for two weeks.\nIt stays yours." });
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE NOT review AND released AND refund_requested_at IS NULL"));
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_support_cases"));
        Assert.Empty((await service.ListAsync("sub-operator", "marketplace", view: "records")).Items);
        var told = (await Notices(setup)).Last();
        Assert.Equal("About your refund for “A winter tale”", told.Content.Subject);
        Assert.StartsWith("You played it for two weeks.\nIt stays yours.", told.Content.Intro);
        Assert.Equal("resolved", (await buyer.Client.GetJsonAsync(Market + "/purchases")).EnumerateArray().Single().Str("refund_status"));
        await buyer.Client.PostJsonAsync(path + "/refund-request", null, HttpStatusCode.Conflict);

        // They disagree and write. Now it can still be refunded, though nothing holds the payment.
        await buyer.Client.PostJsonAsync(path + "/support", new { reason = "purchase", message = "It never opened.", revision = 0 }, HttpStatusCode.Accepted);
        var row = Assert.Single((await service.ListAsync("sub-operator", "marketplace", view: "records")).Items);
        Assert.Equal(["refund", "close", "reply"], row.Actions);
        await Decide(service, "marketplace", "refund", "ch_story");
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_payments WHERE refunded=gross AND payable=0 AND NOT entitled"));
        Assert.Empty((await service.ListAsync("sub-operator", "marketplace", view: "records")).Items);
    }

    [PostgresFact]
    public async Task An_answer_rechecks_the_payment_and_workspace_membership_and_cannot_move_money()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (_, buyer, _) = await PayCreator(setup, stub, client);
        var path = $"{Market}/orders/{stub.Order}";
        await buyer.Client.PostJsonAsync(path + "/refund-request", null, HttpStatusCode.Accepted);
        await buyer.Client.PostJsonAsync(path + "/support", new { reason = "purchase", message = "Where is my refund?", revision = 0 }, HttpStatusCode.Accepted);
        await db.ScalarAsync("UPDATE market_support_cases SET due_at='2020-01-01T00:00:00Z',revision=revision+1");
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        async Task<AdminItem> Latest(string actor = "sub-operator") =>
            (await service.ListAsync(actor, "marketplace", "ch_story", "records")).Items.Single(i => Kind(i) == "payment");
        var held = await Latest();
        Assert.Equal(["refund", "reply"], held.Actions);
        Assert.Equal("2020-01-01T00:00:00Z", held.Values["due"]);
        static AdminChange Message(AdminItem row) => new(row.Id, row.Revision, "Checked refund", Guid.NewGuid(),
            new() { ["message"] = "We are checking the refund." });
        // The answer says how it ended, so the refund is decided first.
        Assert.Equal(HttpStatusCode.Conflict,
            (await service.SendAsync("sub-operator", "marketplace.close", Message(held))).StatusCode);
        async Task<AdminChange> Propose()
        {
            (await service.SendAsync("sub-operator", "marketplace.reply", Message(await Latest()))).EnsureSuccessStatusCode();
            var review = (await service.ListAsync("sub-finance", "marketplace", view: "requests")).Items.Single(i => i.Actions.Contains("approve"));
            return new AdminChange(review.Id, review.Revision, "Verified", Guid.NewGuid());
        }
        var stale = await Propose();
        await db.ScalarAsync("UPDATE market_payments SET pending=true,revision=revision+1");
        Assert.Equal(HttpStatusCode.Conflict,
            (await service.SendAsync("sub-finance", "marketplace.approve", stale)).StatusCode);
        Assert.Equal("reply", Assert.Single((await Latest()).Actions));
        var update = await Propose();
        (await service.SendAsync("sub-finance", "marketplace.approve", update)).EnsureSuccessStatusCode();
        var conflicted = await Propose();
        await db.ScalarAsync("""
            INSERT INTO "WorkspaceMembers" ("WorkspaceId","AccountId","Role","JoinedAt")
            SELECT l.workspace_id,a."Id",'Member',now() FROM market_listings l CROSS JOIN "Accounts" a
            WHERE a."Sub"='sub-operator'
            """);
        Assert.Equal(("", ""), ((await Latest()).Values["message"], (await Latest()).Values["happened"]));
        Assert.Equal(HttpStatusCode.Forbidden,
            (await service.SendAsync("sub-finance", "marketplace.approve", conflicted)).StatusCode);
        Assert.Equal(1, await db.ScalarAsync("""
            SELECT count(*) FROM market_payments WHERE guaranteed_refund AND review AND pending
                AND refund_requested_at IS NOT NULL AND refunded=0
            """));
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_moves"));
        Assert.DoesNotContain(stub.Calls, c => c.Path == "/v1/refunds" && c.Body.Length > 0);
    }
}
