using System.Net;
using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Usage;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using MediatR;
using Accounts.Application.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Accounts.Tests.Api;

/// <summary>
/// The usage API (saas-design.md 12.13). Here a Free Personal workspace has 1.00 USD of included usage
/// per period (Free teams have none); <c>chaox.cloud_cpu_seconds</c> costs 0.00005 USD per second, so 20,000
/// seconds is 1.00 USD. Most tests use the owner's Personal workspace.
/// </summary>
public class UsageLedgerTests
{
    private const string CpuSeconds = "chaox.cloud_cpu_seconds";

    private sealed class Setup : IAsyncDisposable
    {
        public required AccountsApiFactory Factory { get; init; }
        public required TestUser Owner { get; init; }
        public required string WorkspaceId { get; init; }
        public required HttpClient Chaox { get; init; }

        public ValueTask DisposeAsync() => Factory.DisposeAsync();

        public object Body(decimal quantity, string key, string? product = "chaox", string meter = CpuSeconds, string? sub = null, string? workspace = null) =>
            new { workspaceId = workspace ?? WorkspaceId, product, accountSub = sub ?? Owner.Sub, meter, quantity, idempotencyKey = key };

        public Task<JsonElement> ReserveAsync(decimal quantity, string key, HttpStatusCode expected = HttpStatusCode.Created) =>
            Chaox.PostJsonAsync("/v1/usage/reservations", Body(quantity, key), expected);

        public Task<JsonElement> CommitAsync(string id, decimal quantity, HttpStatusCode expected = HttpStatusCode.OK) =>
            Chaox.PostJsonAsync($"/v1/usage/reservations/{id}/commit", new { quantity }, expected);

        public Task<JsonElement> ReleaseAsync(string id, HttpStatusCode expected = HttpStatusCode.NoContent) =>
            Chaox.PostJsonAsync($"/v1/usage/reservations/{id}/release", null, expected);

        public Task<JsonElement> SummaryAsync() => Owner.Client.GetJsonAsync($"/api/workspaces/{WorkspaceId}/usage");
    }

    private static async Task<Setup> CreateAsync(
        IReadOnlyDictionary<string, string?>? settings = null, Action<IServiceCollection>? services = null)
    {
        var factory = new AccountsApiFactory(settings, AccountsApiFactory.OneDollarFree + services);
        var owner = new TestUser(factory, "Owner");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        return new Setup
        {
            Factory = factory,
            Owner = owner,
            WorkspaceId = personal,
            Chaox = factory.ClientFor(TestTokens.Service("chaox-service"))
        };
    }

    /// <summary>A team owned by the setup's owner, with <paramref name="creditUsd"/> of credit (Free teams include no usage).</summary>
    private static async Task<string> TeamAsync(Setup s, decimal creditUsd)
    {
        var team = (await s.Owner.CreateTeamAsync("Acme", "acme")).Str("id");
        if (creditUsd > 0)
            await s.Owner.Client.PostJsonAsync($"/api/workspaces/{team}/dev/credit", new { amountUsd = creditUsd }, HttpStatusCode.OK);
        return team;
    }

    [Fact]
    public async Task CaxadiaChat_HoldsTheSharedPool_AndChargesTheActualTokensOnce()
    {
        await using var s = await CreateAsync();
        var caxadia = s.Factory.ClientFor(TestTokens.Service("caxadia-service"));
        var request = s.Body(606_060, "chat-round-1", "caxadia", "ai_tokens");
        var hold = await caxadia.PostJsonAsync("/v1/usage/reservations", request, HttpStatusCode.Created);
        (await s.ReserveAsync(1, "concurrent-run", HttpStatusCode.PaymentRequired)).Code().Should().Be("usage-limit");

        var commit = $"/v1/usage/reservations/{hold.Str("reservationId")}/commit";
        var actual = new { quantity = 1_200 };
        for (var attempt = 0; attempt < 2; attempt++)
            (await caxadia.PostJsonAsync(commit, actual, HttpStatusCode.OK)).Str("chargedUsd").Should().Be("0.001980");
        var summary = await s.SummaryAsync();
        summary.GetProperty("pool").Str("availableUsd").Should().Be("0.998020");
        var record = summary.GetProperty("recent").EnumerateArray().Single();
        record.Str("meter").Should().Be("caxadia.ai_tokens");
        record.GetProperty("quantity").GetDecimal().Should().Be(1_200);
    }

    [Fact]
    public async Task CaxadiaChat_DeniesViewers()
    {
        await using var s = await CreateAsync();
        var team = await TeamAsync(s, creditUsd: 0);
        var viewer = new TestUser(s.Factory, "Viewer");
        await s.Owner.AddMemberAsync(team, viewer, "viewer");
        var caxadia = s.Factory.ClientFor(TestTokens.Service("caxadia-service"));
        var denied = s.Body(10, "viewer", "caxadia", "ai_tokens", viewer.Sub, team);
        (await caxadia.PostJsonAsync("/v1/usage/reservations", denied, HttpStatusCode.Forbidden)).Code().Should().Be("role-not-allowed");
    }

    [Fact]
    public async Task Reserve_Commit_ChargesThePool()
    {
        await using var s = await CreateAsync();

        var reservation = await s.ReserveAsync(10_000, "run-1");
        reservation.Str("reservationId").Should().StartWith("rsv_");
        reservation.GetProperty("expiresAt").GetDateTime().Should().Be(s.Factory.Time.GetUtcNow().UtcDateTime.AddMinutes(15));

        var held = await s.SummaryAsync();
        held.GetProperty("pool").Str("reservedUsd").Should().Be("0.500000");
        held.GetProperty("pool").Str("availableUsd").Should().Be("0.500000");

        var commit = await s.CommitAsync(reservation.Str("reservationId"), 4_000);
        commit.Str("chargedUsd").Should().Be("0.200000");

        var summary = await s.SummaryAsync();
        summary.Str("scope").Should().Be("workspace");
        summary.GetProperty("pool").Str("includedUsd").Should().Be("1.000000");
        summary.GetProperty("pool").Str("includedUsedUsd").Should().Be("0.200000");
        summary.GetProperty("pool").Str("reservedUsd").Should().Be("0.000000");
        summary.GetProperty("pool").Str("availableUsd").Should().Be("0.800000");
        summary.Str("totalUsd").Should().Be("0.200000");
        summary.GetProperty("byProduct")[0].Str("product").Should().Be("chaox");
        summary.GetProperty("byMember")[0].Str("name").Should().Be("Owner");
        var record = summary.GetProperty("recent")[0];
        record.Str("meter").Should().Be(CpuSeconds);
        record.GetProperty("quantity").GetDecimal().Should().Be(4_000);
        summary.GetProperty("periodStart").GetDateTime().Should().Be(new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc));
        summary.GetProperty("periodEnd").GetDateTime().Should().Be(new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task Reserve_BeyondThePool_Is402WithLinks()
    {
        await using var s = await CreateAsync();
        await s.ReserveAsync(15_000, "a");

        var problem = await s.ReserveAsync(10_000, "b", HttpStatusCode.PaymentRequired);

        problem.Code().Should().Be("usage-limit");
        problem.Str("title").Should().Be("Usage limit reached");
        problem.Str("type").Should().Be("usage-limit");
        problem.GetProperty("links").Str("usage").Should().Be($"http://localhost:8300/w/{s.WorkspaceId}/usage?product=chaox");
        problem.GetProperty("links").Str("upgrade").Should().Be($"http://localhost:8300/w/{s.WorkspaceId}/billing?product=chaox");
        problem.Str("availableUsd").Should().Be("0.250000");
        problem.Str("requestedUsd").Should().Be("0.500000");
    }

    [Fact]
    public async Task Reservations_AreIdempotent()
    {
        await using var s = await CreateAsync();

        var first = await s.ReserveAsync(100, "same-key");
        var again = await s.ReserveAsync(100, "same-key");
        again.Str("reservationId").Should().Be(first.Str("reservationId"));
        (await s.SummaryAsync()).GetProperty("pool").Str("reservedUsd").Should().Be("0.005000", "the retry didn't hold twice");

        (await s.ReserveAsync(200, "same-key", HttpStatusCode.Conflict)).Code().Should().Be("idempotency-key-reused");

        // Keys are per product: Arxtic may use the same key.
        var arxtic = s.Factory.ClientFor(TestTokens.Service("arxtic-service"));
        await arxtic.PostJsonAsync("/v1/usage/reservations", s.Body(10, "same-key", "arxtic", "arxtic.ai_tokens"), HttpStatusCode.Created);

        // Commit is idempotent for the same quantity.
        var id = first.Str("reservationId");
        (await s.CommitAsync(id, 50)).Str("chargedUsd").Should().Be("0.002500");
        (await s.CommitAsync(id, 50)).Str("chargedUsd").Should().Be("0.002500");
        (await s.CommitAsync(id, 60, HttpStatusCode.Conflict)).Code().Should().Be("reservation-committed");
        (await s.SummaryAsync()).Str("totalUsd").Should().Be("0.002500", "the uncommitted Arxtic reservation isn't usage");
    }

    [Fact]
    public async Task Release_FreesTheHold_AndIsIdempotent()
    {
        await using var s = await CreateAsync();
        var id = (await s.ReserveAsync(20_000, "r")).Str("reservationId");
        await s.ReserveAsync(1, "blocked", HttpStatusCode.PaymentRequired);

        await s.ReleaseAsync(id);
        await s.ReleaseAsync(id);

        (await s.SummaryAsync()).GetProperty("pool").Str("availableUsd").Should().Be("1.000000");
        (await s.CommitAsync(id, 1, HttpStatusCode.Conflict)).Code().Should().Be("reservation-released");
        await s.ReserveAsync(1, "now-fits");
    }

    private sealed class ExtendBeforeExpiryLock(IAccountsDbContext db, string id) : IUsagePeriodProvider
    {
        public async Task<UsagePeriod> GetPeriodAsync(string workspaceId, DateTime at, CancellationToken cancellationToken)
        {
            // An extension begun before the deadline committed after the worker selected its batch.
            var reservation = await db.Reservations.SingleAsync(r => r.Id == id, cancellationToken);
            reservation.ExtendTo(at.AddMinutes(5));
            await db.SaveChangesAsync(cancellationToken);
            db.ClearChanges();
            return await CalendarMonthUsagePeriodProvider.MonthOf(at);
        }
    }

    [Fact]
    public async Task ExpiryRechecksTheDeadlineUnderTheLedgerLock()
    {
        await using var s = await CreateAsync();
        var id = (await s.ReserveAsync(10_000, "extended")).Str("reservationId");
        s.Factory.Time.Advance(TimeSpan.FromMinutes(15));
        await s.Factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<IAccountsDbContext>();
            var sweep = new ExpireReservationsCommandHandler(db, new ExtendBeforeExpiryLock(db, id), s.Factory.Time,
                NullLogger<ExpireReservationsCommandHandler>.Instance);
            (await sweep.Handle(new ExpireReservationsCommand(), default)).Should().Be(0);
        });
        (await s.SummaryAsync()).GetProperty("pool").Str("reservedUsd").Should().Be("0.500000");
        s.Factory.Time.Advance(TimeSpan.FromMinutes(5));
        (await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new ExpireReservationsCommand())))
            .Should().Be(1);
    }

    private sealed class BrokenFor(string broken) : IUsagePeriodProvider
    {
        public Task<UsagePeriod> GetPeriodAsync(string workspaceId, DateTime at, CancellationToken cancellationToken) =>
            workspaceId == broken ? throw new InvalidOperationException("broken") : CalendarMonthUsagePeriodProvider.MonthOf(at);
    }

    [Fact]
    public async Task AWorkspaceThatAlwaysFails_DoesntKeepTheOthersHolds()
    {
        await using var s = await CreateAsync();
        await s.ReserveAsync(1, "stuck");
        s.Factory.Time.Advance(TimeSpan.FromMinutes(1));
        var team = await TeamAsync(s, creditUsd: 1);
        await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(1, "next", workspace: team), HttpStatusCode.Created);
        s.Factory.Time.Advance(TimeSpan.FromMinutes(20));

        (await s.Factory.WithScopeAsync(sp => new ExpireReservationsCommandHandler(
            sp.GetRequiredService<IAccountsDbContext>(), new BrokenFor(s.WorkspaceId), s.Factory.Time,
            NullLogger<ExpireReservationsCommandHandler>.Instance).Handle(new ExpireReservationsCommand(), default))).Should().Be(1);
        (await s.Owner.Client.GetJsonAsync($"/api/workspaces/{team}/usage")).GetProperty("pool").Str("reservedUsd").Should().Be("0.000000");
    }

    [Fact]
    public async Task ExpiredReservations_AreReleasedByTheWorker_ButCanStillBeCommitted()
    {
        await using var s = await CreateAsync();
        var expired = (await s.ReserveAsync(10_000, "slow")).Str("reservationId");
        var committed = (await s.ReserveAsync(0.5m, "fast")).Str("reservationId");
        await s.CommitAsync(committed, 0.5m);

        s.Factory.Time.Advance(TimeSpan.FromMinutes(15));
        var count = await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new ExpireReservationsCommand()));

        count.Should().Be(1);
        (await s.SummaryAsync()).GetProperty("pool").Str("reservedUsd").Should().Be("0.000000");
        await s.ReleaseAsync(expired);

        // The usage happened, so a late commit is still charged (without a hold to release).
        (await s.CommitAsync(expired, 1_000)).Str("chargedUsd").Should().Be("0.050000");
        (await s.SummaryAsync()).GetProperty("pool").Str("includedUsedUsd").Should().Be("0.050025");
    }

    [Fact]
    public async Task EndedReservations_ArePruned_AfterTheRetention_ButTheirRecordsStay()
    {
        await using var s = await CreateAsync();
        var committed = (await s.ReserveAsync(1, "old-commit")).Str("reservationId");
        await s.CommitAsync(committed, 1);
        await s.ReleaseAsync((await s.ReserveAsync(1, "old-release")).Str("reservationId"));
        await s.ReserveAsync(1, "old-expire");
        s.Factory.Time.Advance(TimeSpan.FromMinutes(15));
        await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new ExpireReservationsCommand()));

        Task<int> PruneAsync() => s.Factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new PruneReservationsCommand()));

        // Within the retention, and an active reservation whatever its age: kept.
        s.Factory.Time.Advance(PruneReservationsCommand.Retention - TimeSpan.FromHours(1));
        var active = (await s.ReserveAsync(1, "new")).Str("reservationId");
        (await PruneAsync()).Should().Be(0);

        s.Factory.Time.Advance(TimeSpan.FromHours(2));
        (await PruneAsync()).Should().Be(3);
        (await PruneAsync()).Should().Be(0);

        (await s.CommitAsync(committed, 1, HttpStatusCode.NotFound)).Code().Should().Be("reservation-not-found");
        await s.CommitAsync(active, 1);
        var ids = await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<IAccountsDbContext>().Reservations
            .Select(r => r.Id).ToListAsync());
        ids.Should().BeEquivalentTo([active]);
        var records = await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<IAccountsDbContext>().UsageRecords
            .Select(r => r.ReservationId).ToListAsync());
        records.Should().BeEquivalentTo([committed, active]);
    }

    [Fact]
    public async Task Meters_AreNamedWithinTheProduct_OrQualified()
    {
        await using var s = await CreateAsync();

        var local = await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(10, "local", meter: "cloud_cpu_seconds"), HttpStatusCode.Created);
        var qualified = await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(10, "qualified", meter: "chaox.cloud_cpu_seconds"), HttpStatusCode.Created);
        local.Str("reservationId").Should().NotBe(qualified.Str("reservationId"));

        // A retry may name the meter either way: both are the same meter.
        (await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(10, "local", meter: "Chaox.Cloud_CPU_Seconds"), HttpStatusCode.Created))
            .Str("reservationId").Should().Be(local.Str("reservationId"));
        (await s.Chaox.UseAsync(s.Body(100, "ai-1", meter: "ai_tokens"))).Str("chargedUsd").Should().Be("0.000165");
        (await s.Chaox.UseAsync(s.Body(100, "ai-1", meter: "chaox.ai_tokens"))).Str("chargedUsd").Should().Be("0.000165");

        (await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(1, "x", meter: "gpu_seconds"), HttpStatusCode.BadRequest))
            .Code().Should().Be("unknown-meter");
        (await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(1, "y", meter: "chaox.gpu_seconds"), HttpStatusCode.BadRequest))
            .Code().Should().Be("unknown-meter");

        var recent = (await s.SummaryAsync()).GetProperty("recent");
        recent[0].Str("meter").Should().Be("chaox.ai_tokens", "usage is recorded under the catalog key");
    }

    [Fact]
    public async Task Extend_KeepsALongReservationAlive_UpToTheMaximumLifetime()
    {
        await using var s = await CreateAsync();
        var created = s.Factory.Time.GetUtcNow().UtcDateTime;
        var id = (await s.ReserveAsync(1_000, "long-run")).Str("reservationId");
        Task<JsonElement> Extend(int minutes, HttpStatusCode expected = HttpStatusCode.OK, string? reservation = null, HttpClient? client = null) =>
            (client ?? s.Chaox).PostJsonAsync($"/v1/usage/reservations/{reservation ?? id}/extend", new { minutes }, expected);

        s.Factory.Time.Advance(TimeSpan.FromMinutes(10));
        var extended = await Extend(15);
        extended.Str("reservationId").Should().Be(id);
        extended.GetProperty("expiresAt").GetDateTime().Should().Be(created.AddMinutes(25));
        (await Extend(5)).GetProperty("expiresAt").GetDateTime().Should().Be(created.AddMinutes(25), "never shortened");
        (await Extend(15)).GetProperty("expiresAt").GetDateTime().Should().Be(created.AddMinutes(25), "the same call twice has the same effect");

        // Extended reservations don't expire at the original time.
        s.Factory.Time.Advance(TimeSpan.FromMinutes(10));
        (await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new ExpireReservationsCommand()))).Should().Be(0);

        (await Extend(16, HttpStatusCode.BadRequest)).Code().Should().Be("validation");
        (await Extend(0, HttpStatusCode.BadRequest)).Code().Should().Be("validation");
        var arxtic = s.Factory.ClientFor(TestTokens.Service("arxtic-service"));
        (await Extend(5, HttpStatusCode.NotFound, client: arxtic)).Code().Should().Be("reservation-not-found");

        // The app extends every 10 minutes; at most Usage:ReservationMaxLifetime (2 hours) after creation.
        for (var minute = 20; minute <= 100; minute += 10)
        {
            s.Factory.Time.SetUtcNow(created.AddMinutes(minute));
            (await Extend(15)).GetProperty("expiresAt").GetDateTime().Should().Be(created.AddMinutes(minute + 15));
        }
        s.Factory.Time.SetUtcNow(created.AddMinutes(110));
        (await Extend(15, HttpStatusCode.Conflict)).Code().Should().Be("reservation-max-lifetime");
        (await Extend(10)).GetProperty("expiresAt").GetDateTime().Should().Be(created.AddMinutes(120));

        await s.CommitAsync(id, 1_000);
        (await Extend(5, HttpStatusCode.Conflict)).Code().Should().Be("reservation-committed");
        var released = (await s.ReserveAsync(10, "released")).Str("reservationId");
        await s.ReleaseAsync(released);
        (await Extend(5, HttpStatusCode.Conflict, released)).Code().Should().Be("reservation-released");
        var expired = (await s.ReserveAsync(10, "expired")).Str("reservationId");
        s.Factory.Time.Advance(TimeSpan.FromMinutes(16));
        (await Extend(5, HttpStatusCode.Conflict, expired)).Code().Should().Be("reservation-expired",
            "past its expiry, even before the sweep releases it");
        await s.Factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new ExpireReservationsCommand()));
        (await Extend(5, HttpStatusCode.Conflict, expired)).Code().Should().Be("reservation-expired");
    }

    [Fact]
    public async Task ClientsReportOnlyForTheirOwnProduct()
    {
        await using var s = await CreateAsync();

        (await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(1, "x", "arxtic", "arxtic.ai_tokens"), HttpStatusCode.Forbidden))
            .Code().Should().Be("product-mismatch");
        (await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(1, "x", meter: "arxtic.ai_tokens"), HttpStatusCode.BadRequest))
            .Code().Should().Be("meter-product-mismatch");

        var stranger = s.Factory.ClientFor(TestTokens.Service("someone-else"));
        (await stranger.PostJsonAsync("/v1/usage/reservations", s.Body(1, "x"), HttpStatusCode.Forbidden)).Code().Should().Be("unknown-client");

        // Arxtic can't touch Chaox's reservations.
        var id = (await s.ReserveAsync(1, "mine")).Str("reservationId");
        var arxtic = s.Factory.ClientFor(TestTokens.Service("arxtic-service"));
        (await arxtic.PostJsonAsync($"/v1/usage/reservations/{id}/commit", new { quantity = 1 }, HttpStatusCode.NotFound))
            .Code().Should().Be("reservation-not-found");
        await arxtic.PostJsonAsync($"/v1/usage/reservations/{id}/release", null, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Reservations_NeedAMemberWhoMayUseProducts()
    {
        await using var s = await CreateAsync();
        var team = await TeamAsync(s, creditUsd: 1);
        var viewer = new TestUser(s.Factory, "Viewer");
        var outsider = new TestUser(s.Factory, "Outsider");
        await s.Owner.AddMemberAsync(team, viewer, "viewer");
        await outsider.MeAsync();

        foreach (var (sub, code) in new[] { (viewer.Sub, "role-not-allowed"), (outsider.Sub, "not-a-member"), ("sub-unknown", "not-a-member") })
            (await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(1, sub, sub: sub, workspace: team), HttpStatusCode.Forbidden))
                .Code().Should().Be(code);
        await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(1, "owner", workspace: team), HttpStatusCode.Created);
        (await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(1, "w", workspace: "ws_01jbx0000000000000000000zz"), HttpStatusCode.NotFound))
            .Code().Should().Be("workspace-not-found");
        (await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(1, "bad", workspace: "acme"), HttpStatusCode.BadRequest))
            .Code().Should().Be("validation");
        (await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(0, "zero"), HttpStatusCode.BadRequest))
            .Code().Should().Be("validation");
    }

    [Fact]
    public async Task ProductsWithoutFree_AreNotIncluded()
    {
        await using var s = await CreateAsync(services: AccountsApiFactory.Catalog(c => c.Products["chaox"].FreeEnabled = false));

        (await s.ReserveAsync(1, "x", HttpStatusCode.Forbidden)).Code().Should().Be("product-not-included");

        var products = (await s.Owner.Client.GetJsonAsync($"/api/workspaces/{s.WorkspaceId}/entitlements")).GetProperty("products");
        products.EnumerateArray().Single(p => p.Str("product") == "chaox").GetProperty("included").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task IncludedUsageResetsEachPeriod_CreditCarriesOver()
    {
        await using var s = await CreateAsync();
        (await s.Owner.Client.PostJsonAsync($"/api/workspaces/{s.WorkspaceId}/dev/credit", new { amountUsd = 2 }, HttpStatusCode.OK))
            .Str("creditUsd").Should().Be("2.000000");
        await s.Chaox.UseAsync(s.Body(40_000, "big"));
        (await s.SummaryAsync()).GetProperty("pool").Str("availableUsd").Should().Be("1.000000");

        s.Factory.Time.Advance(TimeSpan.FromDays(20)); // into November

        var summary = await s.SummaryAsync();
        summary.GetProperty("pool").Str("includedUsedUsd").Should().Be("0.000000");
        summary.GetProperty("pool").Str("creditUsd").Should().Be("1.000000");
        summary.GetProperty("pool").Str("availableUsd").Should().Be("2.000000");
        summary.Str("totalUsd").Should().Be("0.000000");
        await s.ReserveAsync(40_000, "november");
    }

    [Fact]
    public async Task DevCredit_IsOwnerOnly_AndOnlyInDevelopment()
    {
        await using (var s = await CreateAsync())
        {
            var team = await TeamAsync(s, creditUsd: 0);
            var admin = new TestUser(s.Factory, "Admin");
            await s.Owner.AddMemberAsync(team, admin, "admin");
            (await admin.Client.PostJsonAsync($"/api/workspaces/{team}/dev/credit", new { amountUsd = 1 }, HttpStatusCode.Forbidden))
                .Code().Should().Be("owner-only");
        }

        await using var production = await CreateAsync(new Dictionary<string, string?> { ["App:Environment"] = "Production" });
        await production.Owner.Client.PostJsonAsync($"/api/workspaces/{production.WorkspaceId}/dev/credit", new { amountUsd = 1 }, HttpStatusCode.NotFound);
        (await production.Factory.CreateClient().GetJsonAsync("/api/config")).GetProperty("settings").GetProperty("devCredit").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Members_SeeOnlyTheirOwnUsage()
    {
        await using var s = await CreateAsync();
        var team = await TeamAsync(s, creditUsd: 1);
        var bob = new TestUser(s.Factory, "Bob");
        await s.Owner.AddMemberAsync(team, bob);
        await s.Chaox.UseAsync(s.Body(100, "owner", workspace: team));
        await s.Chaox.UseAsync(s.Body(200, "bob", sub: bob.Sub, workspace: team));

        var mine = await bob.Client.GetJsonAsync($"/api/workspaces/{team}/usage");
        mine.Str("scope").Should().Be("self");
        mine.Str("totalUsd").Should().Be("0.010000");
        mine.GetProperty("recent").GetArrayLength().Should().Be(1);
        mine.GetProperty("pool").Str("includedUsd").Should().Be("0.000000", "Free teams include no usage");
        mine.GetProperty("pool").Str("creditUsd").Should().Be("0.985000", "the pool is the whole workspace's");

        var all = await s.Owner.Client.GetJsonAsync($"/api/workspaces/{team}/usage");
        all.GetProperty("byMember").GetArrayLength().Should().Be(2);
        all.GetProperty("byMember")[0].Str("name").Should().Be("Bob");
    }

    [Fact]
    public async Task Export_IsTheCallersRecordsOfAPeriod_AsCsv()
    {
        await using var s = await CreateAsync();
        var team = await TeamAsync(s, creditUsd: 1);
        var bob = new TestUser(s.Factory, "=HYPERLINK(\"x\"), Bob", email: "bob@example.com");
        await s.Owner.AddMemberAsync(team, bob);
        await s.Chaox.UseAsync(s.Body(100, "owner", workspace: team));
        s.Factory.Time.Advance(TimeSpan.FromMinutes(1));
        await s.Chaox.UseAsync(s.Body(200, "bob", sub: bob.Sub, workspace: team));

        var response = await s.Owner.Client.GetAsync($"/api/workspaces/{team}/usage/export");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/csv");
        response.Content.Headers.ContentDisposition!.FileNameStar.Should().Be("usage-acme-2026-10-01.csv");
        var lines = (await response.Content.ReadAsStringAsync()).Split("\r\n");
        lines[0].Should().StartWith("id,created_at,product,meter,");
        lines.Should().HaveCount(4, "a header, two records and the final line end");
        lines[1].Should().StartWith("usg_").And.Contain($",chaox,{CpuSeconds},100,0.005000,0.000000,0.005000,0.000000,0.000000,")
            .And.Contain(",Owner,owner@example.com,rsv_");
        lines[2].Should().Contain(",\"'=HYPERLINK(\"\"x\"\"), Bob\",bob@example.com,rsv_", "a name can't run as a formula");
        lines[3].Should().BeEmpty();

        // A member exports only their own records.
        var mine = (await bob.Client.GetStringAsync($"/api/workspaces/{team}/usage/export")).Split("\r\n");
        mine.Should().HaveCount(3);
        mine[1].Should().Contain(",200,");

        // Last period, after it ended; the summary lists it.
        s.Factory.Time.Advance(TimeSpan.FromDays(40));
        var summary = await s.Owner.Client.GetJsonAsync($"/api/workspaces/{team}/usage");
        var periods = summary.GetProperty("periods").EnumerateArray().Select(p => p.GetDateTime()).ToList();
        periods.Should().Equal(
            new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc));
        (await s.Owner.Client.GetStringAsync($"/api/workspaces/{team}/usage/export")).Split("\r\n")
            .Should().HaveCount(2, "nothing was used this period");
        (await s.Owner.Client.GetStringAsync($"/api/workspaces/{team}/usage/export?period=2026-10-01T00:00:00Z")).Split("\r\n")
            .Should().HaveCount(4);

        (await s.Owner.Client.GetJsonAsync($"/api/workspaces/{team}/usage/export?period=soon", HttpStatusCode.BadRequest))
            .Str("title").Should().NotBeNullOrEmpty();
        var stranger = new TestUser(s.Factory, "Stranger");
        await stranger.MeAsync();
        await stranger.Client.GetJsonAsync($"/api/workspaces/{team}/usage/export", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Rollups_SumTheRecords_PerDayProductMeterAndMember()
    {
        await using var s = await CreateAsync();
        var team = await TeamAsync(s, creditUsd: 10);
        var bob = new TestUser(s.Factory, "Bob");
        await s.Owner.AddMemberAsync(team, bob);
        var arxtic = s.Factory.ClientFor(TestTokens.Service("arxtic-service"));

        // Oct 15: CPU seconds for both, and Bob's AI tokens.
        await s.Chaox.UseAsync(s.Body(1000, "a", workspace: team));
        var held = await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(500, "b", sub: bob.Sub, workspace: team), HttpStatusCode.Created);
        await s.CommitAsync(held.Str("reservationId"), 2000);
        await s.Chaox.UseAsync(s.Body(500.5m, "c", meter: "ai_tokens", sub: bob.Sub, workspace: team));
        // Oct 16: more CPU seconds for the owner, and Arxtic.
        s.Factory.Time.Advance(TimeSpan.FromDays(1));
        await s.Chaox.UseAsync(s.Body(100, "d", workspace: team));
        await s.Chaox.UseAsync(s.Body(300, "e", workspace: team));
        await arxtic.UseAsync(s.Body(1000, "f", product: "arxtic", meter: "ai_tokens", workspace: team));
        // Reported again, it is counted once.
        await s.Chaox.UseAsync(s.Body(300, "e", workspace: team));

        var (rollups, records) = await s.Factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<IAccountsDbContext>();
            return (await db.UsageDailyRollups.AsNoTracking().ToListAsync(), await db.UsageRecords.AsNoTracking().ToListAsync());
        });
        var expected = records
            .GroupBy(r => (r.WorkspaceId, r.PeriodStart, Day: DateOnly.FromDateTime(r.CreatedAt), r.Product, r.Meter, r.AccountId))
            .Select(g => (g.Key, Amount: g.Sum(r => r.AmountMicros), Quantity: g.Sum(r => r.Quantity), Count: (long)g.Count()))
            .OrderBy(x => x.Key.ToString()).ToList();
        rollups.Select(r => ((r.WorkspaceId, r.PeriodStart, r.Day, r.Product, r.Meter, r.AccountId), Amount: r.AmountMicros, r.Quantity, Count: r.RecordCount))
            .OrderBy(x => x.Item1.ToString()).Should().Equal(expected);
        rollups.Should().HaveCount(5);
        rollups.Sum(r => r.RecordCount).Should().Be(6);

        var summary = await s.Owner.Client.GetJsonAsync($"/api/workspaces/{team}/usage");
        summary.Str("totalUsd").Should().Be("0.172476", "3,400 CPU seconds and 1,500.5 AI tokens");
        summary.GetProperty("byProduct").EnumerateArray().Select(p => (p.Str("product"), p.Str("usd")))
            .Should().Equal(("chaox", "0.170826"), ("arxtic", "0.001650"));
        var meters = summary.GetProperty("byMeter").EnumerateArray().ToList();
        meters.Select(m => m.Str("meter")).Should().Equal(CpuSeconds, "arxtic.ai_tokens", "chaox.ai_tokens");
        meters[0].GetProperty("quantity").GetDecimal().Should().Be(3400);
        meters[0].GetProperty("records").GetInt64().Should().Be(4);
        meters[0].Str("unit").Should().Be("second");
        meters[0].Str("productName").Should().Be("Chaox");
        meters[0].Str("usd").Should().Be("0.170000");
        meters[2].GetProperty("quantity").GetDecimal().Should().Be(500.5m);
        var days = summary.GetProperty("daily").EnumerateArray().ToList();
        days.Select(d => d.Str("day")).Should().Equal("2026-10-15", "2026-10-16");
        days[0].Str("usd").Should().Be("0.150826");
        days[1].GetProperty("byProduct").EnumerateArray().Select(p => (p.Str("product"), p.Str("usd")))
            .Should().Equal(("arxtic", "0.001650"), ("chaox", "0.020000"));
        summary.GetProperty("byMember").EnumerateArray().Select(m => (m.Str("name"), m.Str("usd")))
            .Should().Equal(("Bob", "0.100826"), ("Owner", "0.071650"));

        // A member's own usage only.
        var mine = await bob.Client.GetJsonAsync($"/api/workspaces/{team}/usage");
        mine.Str("totalUsd").Should().Be("0.100826");
        mine.GetProperty("daily").EnumerateArray().Select(d => d.Str("day")).Should().Equal("2026-10-15");
        mine.GetProperty("byMeter").GetArrayLength().Should().Be(2);
        mine.GetProperty("recent").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task Breakdown_ReadsAnyPeriod_WithTheSummarysScope()
    {
        await using var s = await CreateAsync();
        var team = await TeamAsync(s, creditUsd: 1);
        var bob = new TestUser(s.Factory, "Bob");
        await s.Owner.AddMemberAsync(team, bob);
        await s.Chaox.UseAsync(s.Body(100, "owner", workspace: team));
        await s.Chaox.UseAsync(s.Body(200, "bob", sub: bob.Sub, workspace: team));

        var now = await s.Owner.Client.GetJsonAsync($"/api/workspaces/{team}/usage/breakdown");
        now.GetProperty("periodStart").GetDateTime().Should().Be(new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc));
        now.GetProperty("periodEnd").GetDateTime().Should().Be(new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        now.Str("scope").Should().Be("workspace");
        now.Str("totalUsd").Should().Be("0.015000");

        // Next month the summary starts empty; October is listed and still broken down.
        s.Factory.Time.Advance(TimeSpan.FromDays(40));
        var summary = await s.Owner.Client.GetJsonAsync($"/api/workspaces/{team}/usage");
        summary.GetProperty("daily").GetArrayLength().Should().Be(0);
        summary.GetProperty("byMeter").GetArrayLength().Should().Be(0);
        var october = summary.GetProperty("periods")[1].GetDateTime().ToString("O");
        var earlier = await s.Owner.Client.GetJsonAsync($"/api/workspaces/{team}/usage/breakdown?period={Uri.EscapeDataString(october)}");
        earlier.GetProperty("periodStart").GetDateTime().Should().Be(new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc));
        earlier.GetProperty("periodEnd").GetDateTime().Should().Be(new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        earlier.Str("totalUsd").Should().Be("0.015000");
        earlier.GetProperty("byMember").GetArrayLength().Should().Be(2);
        earlier.GetProperty("daily").EnumerateArray().Select(d => d.Str("day")).Should().Equal("2026-10-15");

        var bobs = await bob.Client.GetJsonAsync($"/api/workspaces/{team}/usage/breakdown?period=2026-10-01T00:00:00Z");
        bobs.Str("scope").Should().Be("self");
        bobs.Str("totalUsd").Should().Be("0.010000");
        bobs.GetProperty("byMember").EnumerateArray().Select(m => m.Str("name")).Should().Equal("Bob");

        var none = await s.Owner.Client.GetJsonAsync($"/api/workspaces/{team}/usage/breakdown?period=2026-09-01T00:00:00Z");
        none.Str("totalUsd").Should().Be("0.000000");
        none.GetProperty("periodEnd").GetDateTime().Should().Be(new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc));
        (await s.Owner.Client.GetJsonAsync($"/api/workspaces/{team}/usage/breakdown?period=soon", HttpStatusCode.BadRequest))
            .Str("title").Should().NotBeNullOrEmpty();
        var stranger = new TestUser(s.Factory, "Stranger");
        await stranger.MeAsync();
        await stranger.Client.GetJsonAsync($"/api/workspaces/{team}/usage/breakdown", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task FreeTeams_SpendTheirCredit_ThenEachMembersOwnIncludedUsage()
    {
        await using var s = await CreateAsync();
        var team = await TeamAsync(s, creditUsd: 0);
        var bob = new TestUser(s.Factory, "Bob");
        await s.Owner.AddMemberAsync(team, bob, "member");
        var bobs = (await bob.MeAsync()).GetProperty("workspaces").EnumerateArray().Single(w => w.Str("kind") == "personal").Str("id");
        async Task<JsonElement> PoolAsync(TestUser user, string workspace) =>
            (await user.Client.GetJsonAsync($"/api/workspaces/{workspace}/usage")).GetProperty("pool");
        (await PoolAsync(s.Owner, team)).GetProperty("membersOwn").GetBoolean().Should().BeTrue();
        (await PoolAsync(bob, bobs)).GetProperty("membersOwn").GetBoolean().Should().BeFalse();

        // Bob's run in the team is on Bob's own dollar. A retry is the same reservation, and its commit is charged there.
        var run = s.Body(10_000, "own", sub: bob.Sub, workspace: team);
        var held = await s.Chaox.PostJsonAsync("/v1/usage/reservations", run, HttpStatusCode.Created);
        (await s.Chaox.PostJsonAsync("/v1/usage/reservations", run, HttpStatusCode.Created)).Str("reservationId")
            .Should().Be(held.Str("reservationId"));
        (await PoolAsync(bob, bobs)).Str("reservedUsd").Should().Be("0.500000");
        (await s.CommitAsync(held.Str("reservationId"), 10_000)).Str("chargedUsd").Should().Be("0.500000");
        (await PoolAsync(bob, bobs)).Str("availableUsd").Should().Be("0.500000");
        (await PoolAsync(s.Owner, team)).Str("availableUsd").Should().Be("0.000000");
        (await s.SummaryAsync()).GetProperty("pool").Str("availableUsd").Should().Be("1.000000", "the owner paid nothing");

        // The team's credit pays first.
        await s.Owner.Client.PostJsonAsync($"/api/workspaces/{team}/dev/credit", new { amountUsd = 1 }, HttpStatusCode.OK);
        await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(20_000, "credit", sub: bob.Sub, workspace: team), HttpStatusCode.Created);
        (await PoolAsync(s.Owner, team)).Str("availableUsd").Should().Be("0.000000");
        (await PoolAsync(bob, bobs)).Str("availableUsd").Should().Be("0.500000");

        // Bob's own credit isn't the team's to spend.
        await bob.Client.PostJsonAsync($"/api/workspaces/{bobs}/dev/credit", new { amountUsd = 5 }, HttpStatusCode.OK);
        var refused = await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(10_001, "more", sub: bob.Sub, workspace: team),
            HttpStatusCode.PaymentRequired);
        refused.Code().Should().Be("usage-limit");
        refused.Str("detail").Should().StartWith("Your own included usage");
        await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(10_000, "rest", sub: bob.Sub, workspace: team), HttpStatusCode.Created);
    }

    [Fact]
    public async Task CommitsPastTheHold_AreCharged_AndAnEmptyPoolBlocksReservations()
    {
        await using var s = await CreateAsync();
        var id = (await s.ReserveAsync(100, "small")).Str("reservationId");

        // The usage happened, so the full quantity is charged even though only 100 seconds were held.
        (await s.CommitAsync(id, 30_000)).Str("chargedUsd").Should().Be("1.500000");
        var pool = (await s.SummaryAsync()).GetProperty("pool");
        pool.Str("availableUsd").Should().Be("0.000000");
        pool.Str("onDemandUsd").Should().Be("0.500000");

        (await s.ReserveAsync(1, "blocked", HttpStatusCode.PaymentRequired)).Code().Should().Be("usage-limit");
        await s.Owner.Client.PostJsonAsync($"/api/workspaces/{s.WorkspaceId}/dev/credit", new { amountUsd = 1 }, HttpStatusCode.OK);
        await s.ReserveAsync(1, "credited");

        s.Factory.Time.Advance(TimeSpan.FromDays(20)); // the next period
        (await s.SummaryAsync()).GetProperty("pool").Str("onDemandUsd").Should().Be("0.000000");
    }

    [Theory]
    [InlineData("1.0000000001")]
    [InlineData("0.0000000005")]
    public async Task Quantities_HaveAtMostNineDecimalPlaces(string quantity)
    {
        await using var s = await CreateAsync();

        var problem = await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(decimal.Parse(quantity, System.Globalization.CultureInfo.InvariantCulture), "q"), HttpStatusCode.BadRequest);

        problem.Code().Should().Be("validation");
        problem.GetProperty("errors").TryGetProperty("quantity", out _).Should().BeTrue();
        await s.Chaox.PostJsonAsync("/v1/usage/reservations", s.Body(1.000000001m, "nine"), HttpStatusCode.Created);
    }

    [Fact]
    public async Task HugeCharges_Are400_NeverAnOverflow()
    {
        await using var s = await CreateAsync(services: AccountsApiFactory.Catalog(c =>
            c.Products["chaox"].Meters["chaox.cloud_cpu_seconds"].UnitPriceUsd = 1000m));

        (await s.ReserveAsync(999_999_999_999m, "huge", HttpStatusCode.BadRequest)).Code().Should().Be("charge-too-large");
        var reservation = (await s.ReserveAsync(0.0001m, "tiny")).Str("reservationId");
        (await s.CommitAsync(reservation, 999_999_999_999m, HttpStatusCode.BadRequest)).Code().Should().Be("charge-too-large");
    }

    [Fact]
    public async Task IdenticalReplayAfterAccountDeletionCannotChargeTwiceOrAuthorizeNewUsage()
    {
        await using var s = await CreateAsync();
        var reservation = await s.ReserveAsync(100, "original");
        var id = reservation.Str("reservationId");
        await s.CommitAsync(id.ToUpperInvariant(), 100);
        await s.Owner.Client.PostJsonAsync("/api/account/delete", new { confirmation = "owner@example.com" }, HttpStatusCode.NoContent);
        (await s.ReserveAsync(100, "original")).Str("reservationId").Should().Be(id);
        (await s.CommitAsync(id, 100)).Str("chargedUsd").Should().Be("0.005000");
        await s.ReserveAsync(100, "new", HttpStatusCode.NotFound);
    }
}
