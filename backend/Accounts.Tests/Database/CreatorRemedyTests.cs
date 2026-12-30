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
    public async Task Creator_remedies_keep_case_notes_private_and_require_a_new_team_through_the_appeal()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (seller, buyer, _) = await PayCreator(setup, stub, client);
        var path = $"{Market}/orders/{stub.Order}/support";
        var request = new { reason = "delivery", message = "The story stopped opening.".PadRight(500, 'a'), revision = 0 };
        var appeal = new { reason = "appeal", message = "The last chapter is still missing.".PadRight(500, 'b'), revision = 2 };
        var decision = "Your story is available again.".PadRight(240, 'c');
        var update = "We are checking the chapter.".PadRight(240, 'd');
        await seller.Client.PostJsonAsync(path, request, HttpStatusCode.NotFound);
        await buyer.Client.PostJsonAsync(path, request, HttpStatusCode.Accepted);
        await buyer.Client.PostJsonAsync(path, request, HttpStatusCode.Conflict);
        await new TestUser(setup.Factory, "support").MeAsync();
        await new TestUser(setup.Factory, "appeals").MeAsync();
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        async Task<AdminPage> Cases(string actor) => await service.ListAsync(actor, "remedies", stub.Order.ToString());
        async Task<JsonElement> Receipt() =>
            (await buyer.Client.GetJsonAsync(Market + "/purchases")).EnumerateArray().Single().GetProperty("support");
        async Task<JsonElement> Statement() =>
            (await seller.Client.GetJsonAsync(Market)).GetProperty("sales").EnumerateArray().Single();

        async Task Decide(string proposer, string reviewer, string action, string answer)
        {
            var row = (await Cases(proposer)).Items.Single(i => i.Actions.Contains(action));
            var proposal = new AdminChange(row.Id, row.Revision, "Private investigation", Guid.NewGuid(),
                new() { ["response"] = answer });
            Assert.Equal(HttpStatusCode.Forbidden,
                (await service.SendAsync(buyer.Sub, "remedies." + action, proposal)).StatusCode);
            (await service.SendAsync(proposer, "remedies." + action, proposal)).EnsureSuccessStatusCode();
            Assert.Empty((await Cases(seller.Sub)).Items);
            Assert.Empty((await Cases(buyer.Sub)).Items);
            var review = (await Cases(reviewer)).Items.Single(i => i.Actions.Contains("approve"));
            Assert.Contains(answer, review.Values["details"]);
            Assert.Contains(request.message, review.Values["details"]);
            Assert.InRange(review.Values["details"].Length, 1, 2000);
            var approval = new AdminChange(review.Id, review.Revision, "Checked independently", Guid.NewGuid());
            Assert.Equal(HttpStatusCode.Forbidden,
                (await service.SendAsync(proposer, "remedies.approve", approval)).StatusCode);
            if (proposer == "sub-support")
            {
                Assert.Contains(decision, review.Values["details"]);
                Assert.Contains(appeal.message, review.Values["details"]);
                if (action == "resolve") Assert.Contains(update, review.Values["details"]);
                foreach (var prior in new[] { "sub-operator", "sub-finance" })
                {
                    Assert.Empty((await Cases(prior)).Items);
                    Assert.Equal(HttpStatusCode.Forbidden,
                        (await service.SendAsync(prior, "remedies.approve", approval)).StatusCode);
                }
            }
            for (var attempt = 0; attempt < 2; attempt++)
                (await service.SendAsync(reviewer, "remedies.approve", approval)).EnsureSuccessStatusCode();
            var receipt = await Receipt();
            Assert.Equal(answer, receipt.Str("response"));
            Assert.DoesNotContain("Private investigation", receipt.GetRawText());
            Assert.False(receipt.TryGetProperty("responder", out _));
        }

        await Decide("sub-operator", "sub-finance", "resolve", decision);
        Assert.Equal("resolved", (await Receipt()).Str("status"));
        Assert.Equal(JsonValueKind.Null, (await Statement()).GetProperty("support").ValueKind);
        await buyer.Client.PostJsonAsync(path, appeal, HttpStatusCode.Accepted);
        Assert.Equal("open", (await Statement()).Str("support_notice"));
        await Decide("sub-support", "sub-appeals", "respond", update);
        Assert.Equal("escalated", (await Receipt()).Str("status"));
        var open = (await Cases("sub-support")).Items.Single(i => i.Actions.Contains("resolve"));
        Assert.Contains(request.message, open.Values["details"]);
        Assert.Contains(decision, open.Values["details"]);
        Assert.Contains(appeal.message, open.Values["details"]);
        await Decide("sub-support", "sub-appeals", "resolve", "The chapter is restored.".PadRight(240, 'e'));
        Assert.Equal("final", (await Receipt()).Str("status"));
        Assert.Equal("closed", (await Statement()).Str("support_notice"));
        await buyer.Client.PostJsonAsync(path, new { appeal.reason, appeal.message, revision = 5 }, HttpStatusCode.Conflict);
        Assert.Equal(5, await db.ScalarAsync("SELECT count(*) FROM market_support_history"));
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_support_cases WHERE due_at IS NULL AND responder<>approver"));
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_moves"));

        // A fresh payment issue can reopen a final case. The first decision team stays recused.
        await db.ScalarAsync("UPDATE market_payments SET review=true,hold='recovery',revision=revision+1");
        Assert.Empty((await Cases("sub-finance")).Items);
        Assert.Single((await Cases("sub-support")).Items, i => i.Actions.Contains("respond"));
        Assert.DoesNotContain((await Cases("sub-support")).Items, i => i.Actions.Contains("resolve"));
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
        async Task Resolve(string answer)
        {
            async Task<AdminItem> Find(string action) => (await service.ListAsync("sub-operator", "remedies", stub.Order.ToString()))
                .Items.Single(i => i.Actions.Contains(action));
            var row = await Find("resolve");
            (await service.SendAsync("sub-operator", "remedies.resolve", new AdminChange(row.Id, row.Revision, "Checked", Guid.NewGuid(),
                new() { ["response"] = answer }))).EnsureSuccessStatusCode();
        }
        await Resolve("It is available again.");
        await buyer.Client.PostJsonAsync(path, new { reason = "appeal", message = "A chapter is missing.", revision = 2 }, HttpStatusCode.Accepted);
        await Resolve("The chapter is restored.");
        Assert.Equal(1, await db.ScalarAsync("SELECT count(*) FROM market_support_cases WHERE status='final' AND responder=approver"));
    }

    [PostgresFact]
    public async Task Creator_remedies_recheck_payment_holds_and_workspace_membership_and_cannot_move_money()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings(), Open = true };
        await using var setup = stub.Start(db);
        using var client = setup.Factory.ClientFor(TestTokens.Service("ayrport-service"));
        var (_, buyer, _) = await PayCreator(setup, stub, client);
        await buyer.Client.PostJsonAsync($"{Market}/orders/{stub.Order}/refund-request", null, HttpStatusCode.Accepted);
        await db.ScalarAsync("UPDATE market_support_cases SET due_at='2020-01-01T00:00:00Z',revision=revision+1");
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync("sub-operator");
        async Task<AdminItem> Latest() =>
            (await service.ListAsync("sub-operator", "remedies")).Items.Single(i => i.Actions.Contains("respond"));
        var held = await Latest();
        Assert.Equal("respond", Assert.Single(held.Actions));
        Assert.Contains("Overdue", held.Values["state"]);
        Assert.Contains("Support team", held.Values["state"]);
        Assert.Contains("$20.00 left", held.Values["payment"]);
        Assert.Contains("refund guaranteed", held.Values["payment"]);
        static AdminChange Update(AdminItem row) => new(row.Id, row.Revision, "Checked refund", Guid.NewGuid(),
            new() { ["response"] = "We are checking the refund." });
        Assert.Equal(HttpStatusCode.Conflict,
            (await service.SendAsync("sub-operator", "remedies.resolve", Update(held))).StatusCode);
        async Task<AdminChange> Propose()
        {
            (await service.SendAsync("sub-operator", "remedies.respond", Update(await Latest()))).EnsureSuccessStatusCode();
            var review = (await service.ListAsync("sub-finance", "remedies")).Items.Single(i => i.Actions.Contains("approve"));
            return new AdminChange(review.Id, review.Revision, "Verified", Guid.NewGuid());
        }
        var stale = await Propose();
        await db.ScalarAsync("UPDATE market_payments SET pending=true,revision=revision+1");
        Assert.Equal(HttpStatusCode.Conflict,
            (await service.SendAsync("sub-finance", "remedies.approve", stale)).StatusCode);
        var update = await Propose();
        (await service.SendAsync("sub-finance", "remedies.approve", update)).EnsureSuccessStatusCode();
        var conflicted = await Propose();
        await db.ScalarAsync("""
            INSERT INTO "WorkspaceMembers" ("WorkspaceId","AccountId","Role","JoinedAt")
            SELECT l.workspace_id,a."Id",'Member',now() FROM market_listings l CROSS JOIN "Accounts" a
            WHERE a."Sub"='sub-operator'
            """);
        Assert.Empty((await service.ListAsync("sub-operator", "remedies")).Items);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await service.SendAsync("sub-finance", "remedies.approve", conflicted)).StatusCode);
        Assert.Equal(1, await db.ScalarAsync("""
            SELECT count(*) FROM market_payments WHERE guaranteed_refund AND review AND pending
                AND refund_requested_at IS NOT NULL AND refunded=0
            """));
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_moves"));
        Assert.DoesNotContain(stub.Calls, c => c.Path == "/v1/refunds" && c.Body.Length > 0);
    }
}
