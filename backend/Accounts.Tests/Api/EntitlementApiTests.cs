using System.Net;
using System.Text.Json;
using Accounts.Domain.Common;
using Accounts.Tests.TestSupport;
using FluentAssertions;

namespace Accounts.Tests.Api;

/// <summary>
/// The entitlement API as Ayrport uses it (Ayrport's docs/workspaces.md, "Accounts" and "Limits"): the exact
/// fields of every answer, the unknown-workspace answer, limits that are always a map, and the paid boundary.
/// </summary>
public sealed class EntitlementApiTests
{
    private static readonly string[] AvailabilityFields = ["workspaceId", "workspaceState", "canServe", "paidThrough", "validUntil",
        "permanent", "limits", "endedAt", "grantSource", "revision"];
    private static readonly string[] WorkspaceFields = ["workspaceId", "slug", "name", "kind", "role", "canPublish", "paidThrough"];
    private static readonly string[] ResolveFields = ["workspaceId", "role"];

    private static HttpClient Ayrport(AccountsApiFactory factory) =>
        factory.ClientFor(TestTokens.Service("ayrport-service"));

    private static object Resolve(string workspaceId, string accountSub) => new
    {
        product = "ayrport", workspaceId, accountSub, capability = "publish_games"
    };

    private static Task<JsonElement> AvailabilityAsync(HttpClient service, params string[] workspaceIds) =>
        service.PostJsonAsync("/v1/entitlements/availability", new { product = "ayrport", workspaceIds }, HttpStatusCode.OK);

    private static IEnumerable<string> Fields(JsonElement element) => element.EnumerateObject().Select(p => p.Name);

    [Fact]
    public async Task An_apps_client_and_its_own_product_are_required()
    {
        await using var setup = BillingSetup.Create();
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var body = Resolve(workspace, owner.Sub);

        await setup.Factory.CreateClient().PostJsonAsync("/v1/entitlements/resolve", body, HttpStatusCode.Unauthorized);
        await owner.Client.PostJsonAsync("/v1/entitlements/resolve", body, HttpStatusCode.Unauthorized);
        (await Ayrport(setup.Factory).PostJsonAsync("/v1/entitlements/resolve",
            new { product = "chaox", workspaceId = workspace, accountSub = owner.Sub, capability = "publish_games" },
            HttpStatusCode.Forbidden)).Code().Should().Be("product-mismatch");
        (await Ayrport(setup.Factory).PostJsonAsync("/v1/entitlements/resolve",
            new { workspaceId = workspace, accountSub = owner.Sub, capability = "publish_games" },
            HttpStatusCode.BadRequest)).Code().Should().Be("product-required");
        (await setup.Factory.ClientFor(TestTokens.Service("chaox-service"))
            .PostJsonAsync("/v1/entitlements/resolve", body, HttpStatusCode.Forbidden)).Code()
            .Should().Be("product-mismatch");
        (await setup.Factory.ClientFor(TestTokens.Service("chaox-service")).PostJsonAsync("/v1/entitlements/resolve",
            new { product = "chaox", workspaceId = workspace, accountSub = owner.Sub, capability = "publish_games" },
            HttpStatusCode.BadRequest)).Code().Should().Be("validation", "this instance has no registered serving feature");
        (await Ayrport(setup.Factory).PostJsonAsync("/v1/entitlements/resolve",
            new { product = "ayrport", workspaceId = workspace, accountSub = owner.Sub, capability = "admin" },
            HttpStatusCode.BadRequest)).Code().Should().Be("validation");
    }

    [Fact]
    public async Task Paid_personal_workspace_serves_until_exactly_its_paid_through_time()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var service = Ayrport(setup.Factory);

        var free = (await AvailabilityAsync(service, workspace))[0];
        Fields(free).Should().Equal(AvailabilityFields);
        free.GetProperty("canServe").GetBoolean().Should().BeFalse();
        free.GetProperty("paidThrough").ValueKind.Should().Be(JsonValueKind.Null, "it never paid");
        free.GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null);
        free.GetProperty("limits").GetProperty("games").GetInt32().Should().Be(0, "Free can't publish");

        await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        var paid = (await AvailabilityAsync(service, workspace))[0];
        Fields(paid).Should().Equal(AvailabilityFields);
        paid.Str("workspaceId").Should().Be(workspace);
        paid.GetProperty("canServe").GetBoolean().Should().BeTrue();
        var until = paid.GetProperty("paidThrough").GetDateTimeOffset();
        until.Should().BeAfter(setup.Factory.Time.GetUtcNow());
        paid.GetProperty("validUntil").GetDateTimeOffset().Should().Be(until);
        var limits = paid.GetProperty("limits");
        limits.GetProperty("games").GetInt32().Should().Be(2000);
        limits.GetProperty("published_games").GetInt32().Should().Be(2000);
        limits.GetProperty("upload_bytes_mb").GetInt32().Should().Be(256);
        limits.GetProperty("retained_bytes_mb").GetInt32().Should().Be(51200);
        limits.GetProperty("monthly_delivery_mb").GetInt32().Should().Be(51200);

        var mine = (await service.PostJsonAsync("/v1/entitlements/workspaces",
            new { product = "ayrport", accountSub = owner.Sub }, HttpStatusCode.OK))[0];
        mine.GetProperty("canPublish").GetBoolean().Should().BeTrue();
        mine.GetProperty("paidThrough").GetDateTimeOffset().Should().Be(until);

        // Exclusive: at exactly paid-through, with no renewal from Stripe yet, nothing covers serving (it waits for the
        // renewal, ServingLossFeedTests). It keeps its paidThrough, which tells a lapsed workspace from one the control
        // plane doesn't know.
        setup.Factory.Time.Advance(until - setup.Factory.Time.GetUtcNow());
        var lapsed = (await AvailabilityAsync(service, workspace))[0];
        lapsed.GetProperty("canServe").GetBoolean().Should().BeFalse();
        lapsed.GetProperty("paidThrough").GetDateTimeOffset().Should().Be(until);
        lapsed.GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null);
        lapsed.GetProperty("limits").GetProperty("games").GetInt32().Should().Be(0);
        (await service.PostJsonAsync("/v1/entitlements/workspaces",
                new { product = "ayrport", accountSub = owner.Sub }, HttpStatusCode.OK))[0]
            .GetProperty("canPublish").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Resolve_answers_only_the_role_and_404s_people_who_arent_members()
    {
        await using var setup = BillingSetup.Create();
        var owner = new TestUser(setup.Factory, "Owner");
        var viewer = new TestUser(setup.Factory, "Viewer");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var team = (await owner.CreateTeamAsync("Team")).Str("id");
        await owner.AddMemberAsync(team, viewer, "viewer");
        var service = Ayrport(setup.Factory);

        var role = await service.PostJsonAsync("/v1/entitlements/resolve", Resolve(team, viewer.Sub), HttpStatusCode.OK);
        Fields(role).Should().Equal(ResolveFields);
        role.Str("workspaceId").Should().Be(team);
        role.Str("role").Should().Be("viewer");
        (await service.PostJsonAsync("/v1/entitlements/resolve", Resolve(team, owner.Sub), HttpStatusCode.OK))
            .Str("role").Should().Be("owner", "the role doesn't depend on the plan");
        (await service.PostJsonAsync("/v1/entitlements/resolve", Resolve(team.ToUpperInvariant(), owner.Sub), HttpStatusCode.OK))
            .Str("workspaceId").Should().Be(team.ToUpperInvariant(), "the ID is answered as asked");

        (await service.PostJsonAsync("/v1/entitlements/resolve", Resolve(personal, viewer.Sub), HttpStatusCode.NotFound))
            .Code().Should().Be("workspace-not-found");
        (await service.PostJsonAsync("/v1/entitlements/resolve", Resolve(team, "nobody"), HttpStatusCode.NotFound))
            .Code().Should().Be("workspace-not-found");
        (await service.PostJsonAsync("/v1/entitlements/resolve", Resolve("ws_not-a-workspace", owner.Sub), HttpStatusCode.NotFound))
            .Code().Should().Be("workspace-not-found");

        await owner.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);
        (await service.PostJsonAsync("/v1/entitlements/resolve", Resolve(team, owner.Sub), HttpStatusCode.NotFound))
            .Code().Should().Be("workspace-not-found");
    }

    [Fact]
    public async Task A_paid_personal_plan_does_not_entitle_an_unrelated_team_and_viewers_cannot_publish()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var viewer = new TestUser(setup.Factory, "Viewer");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var team = (await owner.CreateTeamAsync("Team")).Str("id");
        await owner.AddMemberAsync(team, viewer, "viewer");
        var service = Ayrport(setup.Factory);

        await setup.SubscribeAsync(owner, personal, "ayrport", "pro");
        var both = await AvailabilityAsync(service, personal, team);
        both[0].GetProperty("canServe").GetBoolean().Should().BeTrue();
        both[1].GetProperty("canServe").GetBoolean().Should().BeFalse();

        await setup.SubscribeAsync(owner, team, "all-apps", "team", seats: 1);
        (await AvailabilityAsync(service, team))[0].GetProperty("canServe").GetBoolean().Should().BeTrue();
        var viewers = await service.PostJsonAsync("/v1/entitlements/workspaces",
            new { product = "ayrport", accountSub = viewer.Sub }, HttpStatusCode.OK);
        var studio = viewers.EnumerateArray().Single(w => w.Str("workspaceId") == team);
        studio.Str("role").Should().Be("viewer");
        studio.GetProperty("canPublish").GetBoolean().Should().BeFalse("Viewers can't publish, even on a paid plan");
        var owners = await service.PostJsonAsync("/v1/entitlements/workspaces",
            new { product = "ayrport", accountSub = owner.Sub }, HttpStatusCode.OK);
        owners.EnumerateArray().Single(w => w.Str("workspaceId") == team).GetProperty("canPublish").GetBoolean()
            .Should().BeTrue();
    }

    [Fact]
    public async Task Availability_answers_every_id_and_unknown_or_deleted_workspaces_have_no_dates()
    {
        await using var setup = BillingSetup.Create();
        var owner = new TestUser(setup.Factory, "Owner");
        var live = (await owner.CreateTeamAsync("Live")).Str("id");
        var removed = (await owner.CreateTeamAsync("Removed")).Str("id");
        await setup.SubscribeAsync(owner, live, "ayrport", "team", seats: 1);
        await setup.SubscribeAsync(owner, removed, "ayrport", "team", seats: 1);
        await owner.Client.PostJsonAsync($"/api/workspaces/{removed}/billing/cancel", null, HttpStatusCode.OK);
        await owner.Client.DeleteAsync($"/api/workspaces/{removed}", HttpStatusCode.NoContent);
        var unknown = Ids.New(Ids.Workspace, setup.Factory.Time.GetUtcNow());
        var service = Ayrport(setup.Factory);

        var results = await AvailabilityAsync(service, live, removed, unknown, "not-a-workspace", live, live.ToUpperInvariant());
        results.EnumerateArray().Select(r => r.Str("workspaceId"))
            .Should().Equal([live, removed, unknown, "not-a-workspace", live.ToUpperInvariant()], "in order, duplicates once, as asked");
        results.EnumerateArray().Should().OnlyContain(r => Fields(r).SequenceEqual(AvailabilityFields));
        results.EnumerateArray().Select(r => r.Str("workspaceState"))
            .Should().Equal("active", "deleted", "unknown", "unknown", "active");
        results[0].GetProperty("canServe").GetBoolean().Should().BeTrue();
        results[4].GetProperty("canServe").GetBoolean().Should().BeTrue();
        foreach (var gone in results.EnumerateArray().Skip(1).Take(3))
        {
            gone.GetProperty("canServe").GetBoolean().Should().BeFalse();
            gone.GetProperty("paidThrough").ValueKind.Should().Be(JsonValueKind.Null, "a deleted workspace has no dates, even one that paid");
            gone.GetProperty("validUntil").ValueKind.Should().Be(JsonValueKind.Null);
            gone.GetProperty("limits").ValueKind.Should().Be(JsonValueKind.Object);
            gone.GetProperty("limits").EnumerateObject().Should().BeEmpty();
        }

        (await service.PostJsonAsync("/v1/entitlements/availability",
            new { product = "ayrport", workspaceIds = Array.Empty<string>() }, HttpStatusCode.BadRequest))
            .Code().Should().Be("validation");
        (await service.PostJsonAsync("/v1/entitlements/availability",
            new { product = "ayrport", workspaceIds = Enumerable.Range(0, 101).Select(i => $"ws_{i}").ToArray() },
            HttpStatusCode.BadRequest)).Code().Should().Be("validation");
        (await service.PostJsonAsync("/v1/entitlements/availability",
            new { product = "ayrport", workspaceIds = Enumerable.Range(0, 100).Select(i => $"ws_{i}").ToArray() },
            HttpStatusCode.OK)).GetArrayLength().Should().Be(100);
    }

    [Fact]
    public async Task Limits_are_a_map_for_any_product_and_only_its_own_client_may_call()
    {
        await using var setup = BillingSetup.Create();
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");

        var answer = (await setup.Factory.ClientFor(TestTokens.Service("caxadia-service"))
            .PostJsonAsync("/v1/entitlements/availability", new { product = "caxadia", workspaceIds = new[] { workspace } },
                HttpStatusCode.OK))[0];
        Fields(answer).Should().Equal(AvailabilityFields);
        answer.GetProperty("limits").ValueKind.Should().Be(JsonValueKind.Object);
        answer.GetProperty("canServe").GetBoolean().Should().BeFalse("Caxadia's tiers have no publish_games");
        foreach (var stranger in new[] { "caxadia-reader", "caxadia", "Caxadia-service", "-service", "nope-service" })
            (await setup.Factory.ClientFor(TestTokens.Service(stranger))
                    .PostJsonAsync("/v1/entitlements/availability",
                        new { product = "caxadia", workspaceIds = new[] { workspace } }, HttpStatusCode.Forbidden))
                .Code().Should().Be("unknown-client", "only a client named after a catalog app may call");
    }

    [Fact]
    public async Task Scheduled_cancellation_keeps_paid_access_until_the_period_end()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        await setup.SubscribeAsync(owner, workspace, "ayrport", "pro");
        var service = Ayrport(setup.Factory);

        await owner.Client.PostJsonAsync($"/api/workspaces/{workspace}/billing/cancel", null, HttpStatusCode.OK);
        var before = (await AvailabilityAsync(service, workspace))[0];
        before.GetProperty("canServe").GetBoolean().Should().BeTrue();

        var until = before.GetProperty("paidThrough").GetDateTimeOffset();
        setup.Factory.Time.Advance(until - setup.Factory.Time.GetUtcNow());
        var atBoundary = (await AvailabilityAsync(service, workspace))[0];
        atBoundary.GetProperty("canServe").GetBoolean().Should().BeFalse();
        atBoundary.GetProperty("paidThrough").GetDateTimeOffset().Should().Be(until);
    }

    [Fact]
    public async Task Member_workspace_listing_reflects_roles_entitlements_and_deletions()
    {
        await using var setup = BillingSetup.Create(services: AccountsApiFactory.NoFreePublishing);
        var owner = new TestUser(setup.Factory, "Owner");
        var viewer = new TestUser(setup.Factory, "Viewer");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var team = (await owner.CreateTeamAsync("Game Studio", "game-studio")).Str("id");
        var deleted = (await owner.CreateTeamAsync("Deleted Studio", "deleted-studio")).Str("id");
        await owner.AddMemberAsync(team, viewer, "viewer");
        await setup.SubscribeAsync(owner, team, "ayrport", "team", seats: 1);
        await owner.Client.DeleteAsync($"/api/workspaces/{deleted}", HttpStatusCode.NoContent);
        var service = Ayrport(setup.Factory);

        var mine = await service.PostJsonAsync("/v1/entitlements/workspaces",
            new { product = "ayrport", accountSub = owner.Sub }, HttpStatusCode.OK);
        mine.GetArrayLength().Should().Be(2);
        mine.EnumerateArray().Should().OnlyContain(w => Fields(w).SequenceEqual(WorkspaceFields));
        mine[0].Str("workspaceId").Should().Be(personal);
        mine[0].Str("kind").Should().Be("personal");
        mine[0].Str("role").Should().Be("owner");
        mine[0].GetProperty("canPublish").GetBoolean().Should().BeFalse();
        mine[0].GetProperty("paidThrough").ValueKind.Should().Be(JsonValueKind.Null);
        mine[1].Str("workspaceId").Should().Be(team);
        mine[1].Str("slug").Should().Be("game-studio");
        mine[1].Str("name").Should().Be("Game Studio");
        mine[1].Str("kind").Should().Be("team");
        mine[1].GetProperty("canPublish").GetBoolean().Should().BeTrue();
        mine[1].GetProperty("paidThrough").GetDateTimeOffset().Should().BeAfter(setup.Factory.Time.GetUtcNow());

        var viewers = await service.PostJsonAsync("/v1/entitlements/workspaces",
            new { product = "ayrport", accountSub = viewer.Sub }, HttpStatusCode.OK);
        viewers.GetArrayLength().Should().Be(2);
        var studio = viewers.EnumerateArray().Single(w => w.Str("workspaceId") == team);
        studio.Str("role").Should().Be("viewer");
        studio.GetProperty("canPublish").GetBoolean().Should().BeFalse();

        var unknown = await service.PostJsonAsync("/v1/entitlements/workspaces",
            new { product = "ayrport", accountSub = "nonexistent-keycloak-sub" }, HttpStatusCode.OK);
        unknown.GetArrayLength().Should().Be(0);
        (await service.PostJsonAsync("/v1/entitlements/workspaces", new { product = "ayrport" }, HttpStatusCode.BadRequest))
            .Code().Should().Be("validation");
    }

    [Fact]
    public async Task Ayrport_cannot_look_up_a_verified_email()
    {
        await using var setup = BillingSetup.Create();
        await new TestUser(setup.Factory, "Verified", "player@example.com").MeAsync();
        await Ayrport(setup.Factory).PostJsonAsync("/v1/entitlements/identity/resolve",
            new { product = "ayrport", email = "player@example.com" }, HttpStatusCode.NotFound);
    }
}
