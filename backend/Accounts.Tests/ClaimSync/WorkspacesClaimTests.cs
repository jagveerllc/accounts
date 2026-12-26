using System.Net;
using System.Text.Json;
using Accounts.Application.Catalog;
using Accounts.Application.ClaimSync;
using Accounts.Application.Entitlements;
using Accounts.Domain.Workspaces;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.Domain;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.ClaimSync;

public class WorkspacesClaimTests
{
    /// <summary>
    /// The exact JSON written to each product's identity provider attribute (saas-design.md 12.6, 12.15): every workspace,
    /// only that product under <c>products</c>, unlimited limits by name. Changing it breaks the apps.
    /// </summary>
    [Theory]
    [InlineData("arxtic")]
    [InlineData("biostox")]
    [InlineData("caxadia")]
    [InlineData("chaox")]
    [InlineData("ayrport")]
    [InlineData("xygnal")]
    public void Claim_MatchesTheGoldenFile(string product)
    {
        // The shipped catalog, with Biostox without a Free tier: a workspace that doesn't include the product.
        var options = new CatalogOptions();
        Accounts.Api.Startup.CatalogFile.LoadInto(options, AccountsApiFactory.CatalogPath);
        options.Products["biostox"].FreeEnabled = false;
        var catalog = new ProductCatalog(options);
        var teamPlan = new WorkspacePlan("team", ["ayrport", "caxadia", "chaox", "xygnal"], seats: 5);
        var claim = new[]
        {
            WorkspacesClaimBuilder.Entry("ws_01jbx3w2k0personal00000000", "ada", "Personal", WorkspaceKind.Personal,
                WorkspaceRole.Owner, 1, EntitlementCalculator.ComputeProducts(catalog, null)),
            WorkspacesClaimBuilder.Entry("ws_01jbx3w2k0acme000000000000", "acme", "Acme", WorkspaceKind.Team,
                WorkspaceRole.Admin, 12, EntitlementCalculator.ComputeProducts(catalog, teamPlan))
        };

        var json = WorkspacesClaimBuilder.SerializeByProduct(catalog.Products.Keys, claim)[product];

        // ACCOUNTS_UPDATE_GOLDEN=1 writes the files instead: look at the difference before committing it.
        if (Environment.GetEnvironmentVariable("ACCOUNTS_UPDATE_GOLDEN") == "1")
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "../../../Golden", $"workspaces-claim-{product}.json"), json + "\n");
        json.Should().Be(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Golden", $"workspaces-claim-{product}.json")).Trim());
    }

    [Fact]
    public async Task Builder_PutsPersonalFirst_ThenByName_SkipsDeleted_AndCapsAt50()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada", username: "ada");
        var gone = (await ada.CreateTeamAsync("Gone")).Str("id");
        await ada.Client.DeleteAsync($"/api/workspaces/{gone}", HttpStatusCode.NoContent);
        foreach (var name in new[] { "zeta", "Alpha", "beta" })
            await ada.CreateTeamAsync(name);
        var accountId = await ada.AccountIdAsync();

        var claim = await factory.WithScopeAsync(sp => sp.GetRequiredService<WorkspacesClaimBuilder>().BuildAsync(accountId, default));

        claim.Select(c => c.Name).Should().Equal("Personal", "Alpha", "beta", "zeta");
        claim[0].Kind.Should().Be("personal");
        claim[0].Products.Keys.Should().Equal("arxtic", "ayrport", "biostox", "caxadia", "chaox", "xygnal");
        claim[0].Products["chaox"].Limits["simulations"].Should().Be(50);
        claim[0].Products["arxtic"].Limits.Should().ContainKey("projects");

        await ada.HasOldTeamsAsync(50);
        var capped = await factory.WithScopeAsync(sp => sp.GetRequiredService<WorkspacesClaimBuilder>().BuildAsync(accountId, default));
        capped.Should().HaveCount(WorkspacesClaimBuilder.MaxWorkspaces);
        capped[0].Kind.Should().Be("personal");
        var bytes = WorkspacesClaimBuilder.SerializeFor("chaox", capped).Length;
        // About 17.7 KB with the example catalog's Chaox entitlements (six limits, two unlimited, two features on Free).
        // Headers and the products' claim parsers allow 32 KB; this keeps a wide margin.
        bytes.Should().BeLessThan(20_000, "one product's claim for 50 workspaces must fit comfortably in an access token");
    }
}

public class ClaimSyncOutboxTests
{
    private sealed class RecordingWriter : IClaimWriter
    {
        public List<(string Sub, string Json)> Writes { get; } = [];
        public Exception? Fail { get; set; }
        public Func<Task>? During { get; set; }

        /// <summary>Records the Chaox claim (every product's claim lists the same workspaces).</summary>
        public async Task<ClaimWriteResult> WriteAsync(
            string sub, IReadOnlyDictionary<string, string> claimsByProduct, CancellationToken cancellationToken)
        {
            if (Fail is not null)
                throw Fail;
            if (During is not null)
                await During();
            claimsByProduct.Keys.Should().BeEquivalentTo(["arxtic", "ayrport", "biostox", "caxadia", "chaox", "xygnal"]);
            Writes.Add((sub, claimsByProduct["chaox"]));
            return ClaimWriteResult.Written;
        }
    }

    private static async Task<List<string>> QueuedAsync(AccountsApiFactory factory) =>
        await factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().ClaimSyncRequests
            .Select(r => r.AccountId).Distinct().ToListAsync());

    [Fact]
    public async Task MembershipRoleAndNameChanges_EnqueueTheAffectedAccounts()
    {
        var writer = new RecordingWriter();
        await using var factory = new AccountsApiFactory(configureServices: s => s.AddSingleton<IClaimWriter>(writer));
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob");
        var ownerId = await owner.AccountIdAsync();
        var bobId = await bob.AccountIdAsync();
        (await QueuedAsync(factory)).Should().BeEquivalentTo([ownerId, bobId], "new accounts get a Personal workspace");
        await factory.ProcessClaimSyncAsync();
        (await QueuedAsync(factory)).Should().BeEmpty();

        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        (await QueuedAsync(factory)).Should().Equal(ownerId);
        await factory.ProcessClaimSyncAsync();

        var invitation = await owner.InviteAsync(team, bob.Email);
        (await QueuedAsync(factory)).Should().BeEmpty("a pending invitation changes nobody's claim");

        await bob.AcceptAsync(invitation.Str("acceptUrl"));
        (await QueuedAsync(factory)).Should().Equal(bobId);
        await factory.ProcessClaimSyncAsync();

        await owner.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{bobId}", new { role = "admin" }, HttpStatusCode.OK);
        (await QueuedAsync(factory)).Should().Equal(bobId);
        await factory.ProcessClaimSyncAsync();

        await owner.Client.PatchJsonAsync($"/api/workspaces/{team}", new { name = "Acme Inc" }, HttpStatusCode.OK);
        (await QueuedAsync(factory)).Should().BeEquivalentTo([ownerId, bobId]);
        await factory.ProcessClaimSyncAsync();

        var last = writer.Writes.Last(w => w.Sub == bob.Sub).Json;
        using var claim = JsonDocument.Parse(last);
        var acme = claim.RootElement.EnumerateArray().Single(w => w.GetProperty("id").GetString() == team);
        acme.GetProperty("name").GetString().Should().Be("Acme Inc");
        acme.GetProperty("role").GetString().Should().Be("admin");

        await owner.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);
        (await QueuedAsync(factory)).Should().BeEquivalentTo([ownerId, bobId]);
        await factory.ProcessClaimSyncAsync();
        writer.Writes.Last(w => w.Sub == bob.Sub).Json.Should().NotContain(team);

        var synced = await factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().Accounts.SingleAsync(a => a.Id == bobId));
        synced.ClaimSyncedAt.Should().NotBeNull();
        synced.ClaimSyncError.Should().BeNull();
    }

    [Fact]
    public async Task Failures_AreRetriedWithBackoff_AndRecorded()
    {
        var writer = new RecordingWriter { Fail = new HttpRequestException("Keycloak is down") };
        await using var factory = new AccountsApiFactory(configureServices: s => s.AddSingleton<IClaimWriter>(writer));
        var ada = new TestUser(factory, "Ada");
        var adaId = await ada.AccountIdAsync();

        (await factory.ProcessClaimSyncAsync()).Should().Be(1);

        var (request, account) = await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            return (await db.ClaimSyncRequests.SingleAsync(), await db.Accounts.SingleAsync(a => a.Id == adaId));
        });
        request.Attempts.Should().Be(1);
        request.LastError.Should().Contain("Keycloak is down");
        request.NextAttemptAt.Should().BeOnOrAfter(factory.Time.GetUtcNow().UtcDateTime.AddSeconds(5));
        account.ClaimSyncError.Should().Contain("Keycloak is down");
        account.ClaimSyncedAt.Should().BeNull();

        (await factory.ProcessClaimSyncAsync()).Should().Be(0, "not due yet");

        writer.Fail = null;
        factory.Time.Advance(TimeSpan.FromSeconds(7));
        (await factory.ProcessClaimSyncAsync()).Should().Be(1);
        (await QueuedAsync(factory)).Should().BeEmpty();
        writer.Writes.Should().ContainSingle(w => w.Sub == ada.Sub);
    }

    [Fact]
    public async Task RowsQueuedDuringASync_StayQueued()
    {
        var writer = new RecordingWriter();
        await using var factory = new AccountsApiFactory(configureServices: s => s.AddSingleton<IClaimWriter>(writer));
        var ada = new TestUser(factory, "Ada");
        var adaId = await ada.AccountIdAsync();
        writer.During = () => factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            db.ClaimSyncRequests.Add(Accounts.Domain.ClaimSync.ClaimSyncRequest.For(adaId, factory.Time.GetUtcNow().UtcDateTime));
            await db.SaveChangesAsync();
        });

        await factory.ProcessClaimSyncAsync();

        (await QueuedAsync(factory)).Should().Equal(adaId);
        writer.During = null;
        await factory.ProcessClaimSyncAsync();
        (await QueuedAsync(factory)).Should().BeEmpty();
    }

    [Fact]
    public void RetryDelay_DoublesUpToTheMaximum()
    {
        var options = new ClaimSyncOptions { RetryBaseDelay = TimeSpan.FromSeconds(5), RetryMaxDelay = TimeSpan.FromMinutes(1) };

        options.RetryDelay(1, 0).Should().Be(TimeSpan.FromSeconds(5));
        options.RetryDelay(2, 0).Should().Be(TimeSpan.FromSeconds(10));
        options.RetryDelay(4, 0).Should().Be(TimeSpan.FromSeconds(40));
        options.RetryDelay(10, 0).Should().Be(TimeSpan.FromMinutes(1));
        options.RetryDelay(1, 1).Should().Be(TimeSpan.FromSeconds(6));
    }
}
