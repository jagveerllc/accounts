using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Accounts.Application.Accounts;
using Accounts.Application.Profiles;
using Accounts.Infrastructure.Persistence;
using Accounts.Infrastructure.Profiles;
using Accounts.Tests.TestSupport;
using Administration.Domain;
using Administration.Infrastructure;
using Administration.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Accounts.AdministrationInterop;

public sealed class SupportFlowTests
{
    private static TemporaryDatabase? NewDatabase() =>
        string.IsNullOrWhiteSpace(PostgresFactAttribute.ServerConnectionString) ? null : TemporaryDatabase.Create();

    [Fact]
    public async Task Erasure_receipt_stays_pending_until_the_issuer_deletion_and_remains_private()
    {
        var queue = $"privacy-{Guid.NewGuid():N}";
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await using var database = NewDatabase();
        await using var accounts = new AccountsApiFactory(new Dictionary<string, string?>
        {
            ["ProfileSupport:InstanceId"] = queue,
            ["ProfileSupport:DeletionReceiptKey"] = key
        }, postgresConnectionString: database?.ConnectionString);
        var member = new TestUser(accounts, "applicant");
        await member.MeAsync();
        await using var desk = new ConsoleFactory
        {
            UseCases = true, Queue = queue, Receipts = accounts.Server.CreateHandler()
        };
        desk.ReceiptKeys[1] = key;
        using var reviewer = desk.Connect("reviewer");
        await using var intake = desk.Services.CreateAsyncScope();
        var ticket = await intake.ServiceProvider.GetRequiredService<CaseDesk>().Open(
            new Intake(queue, "privacy", null, "Delete my account", null, false, Guid.NewGuid(), new string('a', 64)),
            member.Sub, default);
        async Task<CaseView> Act(CaseAction action)
        {
            using var response = await reviewer.PostAsJsonAsync($"/api/cases/{ticket.Id}/actions", action);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<CaseView>())!;
        }
        const string check = "check/account-deletion";
        var verified = await Act(new(Guid.NewGuid(), ticket.Revision, "verify-erasure", "Verified applicant"));
        var pending = await Act(new(Guid.NewGuid(), verified.Revision, check, "Check account"));
        Assert.Contains(check, pending.Actions);

        // Accounts uses a fixed clock. Ensure this self-service deletion follows the case intake.
        var afterIntake = new DateTimeOffset(ticket.ReceivedAt).AddSeconds(1);
        if (accounts.Time.GetUtcNow() < afterIntake) accounts.Time.SetUtcNow(afterIntake);
        using var signedIn = member.SignedInAt(accounts.Time.GetUtcNow());
        await signedIn.PostJsonAsync("/api/account/delete", new { confirmation = member.Email }, HttpStatusCode.NoContent);
        var waiting = await Act(new(Guid.NewGuid(), pending.Revision, check, "Check issuer"));
        Assert.Contains(check, waiting.Actions);
        Assert.Equal(1, await accounts.WithScopeAsync(sp =>
            sp.GetRequiredService<IdentityDeletionProcessor>().ProcessDueAsync(default)));
        var final = new CaseAction(Guid.NewGuid(), waiting.Revision, check, "Confirm deletion");
        var confirmed = await Act(final);
        Assert.Equal(confirmed.Revision, (await Act(final)).Revision);
        Assert.DoesNotContain(check, confirmed.Actions);
        Assert.Contains("check/mail", confirmed.Actions);
        Assert.DoesNotContain("resolve", confirmed.Actions);

        await using var db = desk.Database();
        var saved = await db.Cases.Include(c => c.History).SingleAsync(c => c.Id == ticket.Id);
        Assert.Equal(2, saved.History.Count(e => e.Action == "pending/account-deletion"));
        var proof = Assert.Single(saved.History, e => e.Action == "confirm/account-deletion");
        Assert.Equal("internal", proof.Audience);
        Assert.Matches(@"Receipt [a-f0-9]{64}\.", proof.Message);
        Assert.DoesNotContain(member.Sub, proof.Message);
        var visible = Assert.Single(saved.View(member.Sub, false, false, DateTime.UtcNow).Messages);
        Assert.Equal("Delete my account", visible.Message);
    }

    [Fact]
    public async Task Profile_report_replay_and_staff_decision_reach_the_product_once()
    {
        var queue = $"identity-{Guid.NewGuid():N}";
        await using var desk = new ConsoleFactory { UseCases = true, Queue = queue, ItemKind = "profile" };
        using var reviewer = desk.Connect("reviewer");
        await using var database = NewDatabase();
        const string origin = "https://app.caxadia.test";
        await using var accounts = new AccountsApiFactory(new Dictionary<string, string?>
        {
            ["App:ProductLinks:caxadia:AppUrl"] = origin,
            ["ProfileSupport:Enabled"] = "true",
            ["ProfileSupport:Origin"] = "https://support.example.test",
            ["ProfileSupport:InstanceId"] = queue,
            ["ProfileSupport:ServiceKey"] = desk.MachineKey
        }, services => services.AddHttpClient(ProfileSupportClient.Name)
            .ConfigurePrimaryHttpMessageHandler(desk.Server.CreateHandler), database?.ConnectionString);

        var owner = new TestUser(accounts, "writer");
        var reporter = new TestUser(accounts, $"reader-{Guid.NewGuid():N}");
        var profile = await owner.PersonalIdAsync();
        await reporter.MeAsync();
        using var product = accounts.ClientFor(TestTokens.Service("caxadia-service"));
        var item = new { kind = "profile", id = profile, version = "1", url = origin + "/p/1", title = "Public profile" };
        var input = new { reporter = reporter.Sub, item, category = "spam", requestId = Guid.NewGuid() };
        const string reports = "/v1/reports";
        await reporter.Client.PostJsonAsync(reports, input, HttpStatusCode.Unauthorized);
        var result = await product.PostJsonAsync(reports, input, HttpStatusCode.Created);
        var replay = await product.PostJsonAsync(reports, input, HttpStatusCode.Created);
        Assert.Equal(result.Str("id"), replay.Str("id"));
        var invalid = await product.PostJsonAsync(reports, input with { category = "unsafe" }, HttpStatusCode.ServiceUnavailable);
        Assert.Equal("support-unavailable", invalid.Code());

        await using var cases = desk.Database();
        var ticket = await cases.Cases.Include(c => c.History).SingleAsync(c => c.Instance == queue);
        Assert.Equal(result.Str("id"), ticket.Id.ToString("D"));
        Assert.Equal(profile, ticket.ItemId);
        Assert.Equal(owner.Sub, ticket.Owner);
        Assert.Equal(reporter.Sub, ticket.Applicant);
        Assert.Equal(input.requestId, Assert.Single(ticket.History).RequestId);
        var decision = new CaseAction(Guid.NewGuid(), ticket.Revision, "restrict", "Confirmed violation");
        async Task ApplyDecision()
        {
            using var reply = await reviewer.PostAsJsonAsync($"/api/cases/{ticket.Id}/actions", decision);
            reply.EnsureSuccessStatusCode();
            await accounts.WithScopeAsync(sp => sp.GetRequiredService<ProfileRestrictionProcessor>().RunAsync(default));
        }
        await ApplyDecision();
        var feed = await product.GetJsonAsync("/v1/report-decisions");
        var restriction = Assert.Single(feed.GetProperty("events").EnumerateArray());
        Assert.True(restriction.GetProperty("hidden").GetBoolean());
        Assert.Equal(profile, restriction.Str("itemId"));
        Assert.False(restriction.TryGetProperty("sub", out _));

        await ApplyDecision();
        var cursor = feed.GetProperty("nextCursor").GetInt64();
        var next = await product.GetJsonAsync($"/v1/report-decisions?after={cursor}");
        Assert.Empty(next.GetProperty("events").EnumerateArray());
        var head = await cases.Heads.SingleAsync(h => h.Instance == queue);
        Assert.Equal(1, head.Position);
        Assert.Equal(head.Position, head.Acknowledged);
        await accounts.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            Assert.False(await db.ReportCases.AnyAsync());
            Assert.False(await db.Reports.AnyAsync());
            Assert.True((await db.CardAsync(profile, default)).Hidden);
        });
    }
}
