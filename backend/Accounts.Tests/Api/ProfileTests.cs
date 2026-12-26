using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Accounts.Application.Common;
using Accounts.Application.Email;
using Accounts.Application.Notifications;
using Accounts.Application.Profiles;
using Accounts.Domain.Profiles;
using Accounts.Infrastructure.Email;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

/// <summary>
/// One handle and profile for every app (saas-design.md 12.19): the pages people edit them on, what the apps read, follows and
/// blocks, and what a moderator can take away.
/// </summary>
public sealed class ProfileTests
{
    private static readonly Dictionary<string, string?> Settings = new()
    {
        ["Operator:Subjects:0"] = "sub-mod", ["App:ProductLinks:caxadia:AppUrl"] = "https://app.caxadia.test"
    };

    private static AccountsApiFactory Factory(IEmailSender? sender = null) => new(Settings, services =>
    {
        AccountsApiFactory.FreeMemberLimit(10)(services);
        AccountsApiFactory.Catalog(catalog => catalog.Products["caxadia"].Tiers["free"].Features!.Add("agent_members"))(services);
        if (sender is not null)
            services.AddSingleton(sender);
    });

    private static HttpClient Caxadia(AccountsApiFactory factory) =>
        factory.ClientFor(TestTokens.Service("caxadia-service"));

    private static HttpClient Ayrport(AccountsApiFactory factory) =>
        factory.ClientFor(TestTokens.Service("ayrport-service"));

    private static async Task<JsonElement[]> KnowAsync(HttpClient app, params string[] ids) =>
        (await app.PostJsonAsync("/v1/profiles", new { ids }, HttpStatusCode.OK)).GetProperty("profiles").EnumerateArray().ToArray();

    private static async Task<(JsonElement[] Events, long Next)> ChangesAsync(HttpClient app, long after = 0, int limit = 100)
    {
        var page = await app.GetJsonAsync($"/v1/profile-changes?after={after}&limit={limit}");
        return (page.GetProperty("events").EnumerateArray().ToArray(), page.GetProperty("nextCursor").GetInt64());
    }

    /// <summary>What an app hears, in short: <c>profile ada</c>, <c>follow ws_1 ws_2 on</c>.</summary>
    private static string Short(JsonElement e) => e.Str("kind") == "profile"
        ? "profile " + (e.GetProperty("profile") is { ValueKind: JsonValueKind.Object } card ? card.GetProperty("handle").GetString() ?? "-" : "gone")
        : $"{e.Str("kind")} {e.Str("profileId")} {e.Str("targetId")} {State(e)}";

    private static string State(JsonElement e) => (e.GetProperty("on").GetBoolean(), e.TryGetProperty("since", out _)) switch
    {
        (true, true) => "on",
        (false, false) => "off",
        _ => "no time"
    };

    private static Task<JsonElement> SetAsync(
        HttpClient app, string source, string list, string target, HttpStatusCode expected = HttpStatusCode.NoContent) =>
        app.PutJsonAsync($"/v1/profiles/{source}/{list}/{target}", new { }, expected);

    private static Task<JsonElement> EndAsync(HttpClient app, string source, string list, string target) =>
        app.DeleteAsync($"/v1/profiles/{source}/{list}/{target}", HttpStatusCode.NoContent);

    private static async Task<string[]> ListAsync(TestUser user, string id, string list) =>
        (await user.Client.GetJsonAsync($"/api/profiles/{id}/{list}")).GetProperty("items").EnumerateArray().Select(i => i.Str("id")).ToArray();

    private static async Task<JsonElement> AddAgentAsync(
        HttpClient app, string team, TestUser actor, string? handle, HttpStatusCode expected = HttpStatusCode.Created) =>
        await app.PostJsonAsync($"/v1/workspaces/{team}/agents",
            new { product = "caxadia", actorSub = actor.Sub, agentRef = "ref-" + handle, name = "Helper", role = "member", handle }, expected);

    /// <summary>The start and end of a JPEG with these dimensions, which is all that the server reads.</summary>
    internal static byte[] Jpeg(int width = 256, int height = 256, int bytes = 200)
    {
        byte[] start =
        [
            0xFF, 0xD8,
            0xFF, 0xC0, 0, 11, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 1, 1, 0x11, 0,
            0xFF, 0xDA, 0, 8, 1, 1, 0, 0, 63, 0
        ];
        return [.. start, .. new byte[bytes - start.Length - 2], 0xFF, 0xD9];
    }

    [Fact]
    public async Task A_person_picks_a_handle_and_nothing_is_public_before()
    {
        await using var factory = Factory();
        var ada = new TestUser(factory, "Ada");
        var id = await ada.PersonalIdAsync();
        var app = Caxadia(factory);

        var card = (await KnowAsync(app, id, "ws_unknown")).Should().ContainSingle().Subject;
        (card.Str("id"), card.Str("kind"), card.Str("sub"), card.GetProperty("hidden").GetBoolean()).Should().Be((id, "person", ada.Sub, false));
        foreach (var empty in new[] { "teamId", "handle", "name", "bio", "picture" })
            card.GetProperty(empty).ValueKind.Should().Be(JsonValueKind.Null, empty + " isn't taken from sign-in");

        (await ada.ChangeHandleAsync(id, "ada")).Str("handle").Should().Be("ada");
        var me = await ada.MeAsync();
        me.Str("handle").Should().Be("ada");
        me.GetProperty("workspaces")[0].Str("slug").Should().Be("ada", "the handle is the workspace's address");

        await ada.Client.PutJsonAsync($"/api/profiles/{id}",
            new { name = " Ada Lovelace ", bio = "First\r\n\r\nprogrammer", links = new[] { "https://ada.example/", "", "https://ada.example/" } }, HttpStatusCode.OK);
        var (events, next) = await ChangesAsync(app);
        card = events.Should().ContainSingle("a newer change replaces the one before").Subject.GetProperty("profile");
        (card.Str("handle"), card.Str("name"), card.Str("bio")).Should().Be(("ada", "Ada Lovelace", "First\n\nprogrammer"));
        card.GetProperty("links").EnumerateArray().Select(l => l.GetString()).Should().Equal("https://ada.example/");
        (await ChangesAsync(app, next)).Should().BeEquivalentTo((Array.Empty<JsonElement>(), next));
        (await ChangesAsync(Ayrport(factory))).Events.Should().BeEmpty("Ayrport doesn't know Ada");
    }

    [Fact]
    public async Task A_handle_is_nobody_elses_for_good()
    {
        await using var factory = Factory();
        var (ada, bob, mod) = (new TestUser(factory, "Ada"), new TestUser(factory, "Bob"), new TestUser(factory, "Mod"));
        var id = await ada.WithHandleAsync();
        var bobs = await bob.PersonalIdAsync();
        async Task RefusedAsync(string handle, string code, HttpStatusCode status = HttpStatusCode.BadRequest)
        {
            (await bob.ChangeHandleAsync(bobs, handle, status)).Code().Should().Be(code);
            var check = await bob.Client.GetJsonAsync($"/api/handles/{Uri.EscapeDataString(handle)}?profileId={bobs}");
            check.GetProperty("available").GetBoolean().Should().BeFalse();
            check.Str("reason").Should().NotBeEmpty();
        }

        await RefusedAsync("ada", "handle-taken", HttpStatusCode.Conflict);
        await RefusedAsync("Bob!", "invalid-handle");
        await RefusedAsync("ab", "invalid-handle");
        foreach (var reserved in new[] { "admin", "caxadia", "caxadia-support" })
            await RefusedAsync(reserved, "handle-reserved");
        await mod.ChangeHandleAsync(await mod.PersonalIdAsync(), "caxadia-support");

        // The first change is free. The old handle leads to the new one and stays Ada's.
        await ada.ChangeHandleAsync(id, "countess");
        await RefusedAsync("ada", "handle-taken", HttpStatusCode.Conflict);
        var card = (await KnowAsync(Caxadia(factory), id)).Single();
        card.Str("handle").Should().Be("countess");
        card.GetProperty("oldHandles").EnumerateArray().Select(h => h.GetString()).Should().Equal("ada");

        (await ada.ChangeHandleAsync(id, "lady", HttpStatusCode.Conflict)).Code().Should().Be("handle-changed-recently");
        await ada.ChangeHandleAsync(id, "countess");
        (await ada.Client.GetJsonAsync($"/api/profiles/{id}")).GetProperty("handleFixedUntil").GetDateTime()
            .Should().Be(factory.Time.GetUtcNow().UtcDateTime.AddDays(30));
        factory.Time.Advance(TimeSpan.FromDays(30));
        var later = ada.SignedInAt(factory.Time.GetUtcNow());
        (await later.PutJsonAsync($"/api/profiles/{id}/handle", new { handle = "ada" }, HttpStatusCode.OK)).Str("handle").Should().Be("ada");
        (await KnowAsync(Caxadia(factory), id)).Single().GetProperty("oldHandles").EnumerateArray().Select(h => h.GetString()).Should().Equal("countess");
    }

    [Fact]
    public async Task Teams_and_agents_take_handles_from_the_same_set_and_only_Owners_and_Admins_edit_them()
    {
        await using var factory = Factory();
        var (ada, bob, eve) = (new TestUser(factory, "Ada"), new TestUser(factory, "Bob"), new TestUser(factory, "Eve"));
        await ada.WithHandleAsync();
        await eve.MeAsync();
        var app = Caxadia(factory);
        (await ada.Client.PostJsonAsync("/api/workspaces", new { name = "Ada's", slug = "ada" }, HttpStatusCode.Conflict)).Code().Should().Be("handle-taken");
        var team = (await ada.CreateTeamAsync("Acme", "acme")).Str("id");
        await ada.AddMemberAsync(team, bob);

        (await AddAgentAsync(app, team, ada, "acme", HttpStatusCode.Conflict)).Code().Should().Be("handle-taken");
        (await AddAgentAsync(app, team, ada, "Not-One", HttpStatusCode.BadRequest)).Code().Should().Be("invalid-handle");
        var agent = (await AddAgentAsync(app, team, ada, "acme-bot")).GetProperty("agent").Str("agentId");
        (await bob.ChangeHandleAsync(await bob.PersonalIdAsync(), "acme-bot", HttpStatusCode.Conflict)).Code().Should().Be("handle-taken");

        var cards = await KnowAsync(app, team, agent);
        cards.Select(c => (c.Str("kind"), c.Str("handle"), c.Str("name"), c.GetProperty("teamId").GetString(), c.GetProperty("sub").GetString()))
            .Should().BeEquivalentTo([("team", "acme", "Acme", (string?)null, (string?)null), ("agent", "acme-bot", "Helper", team, null)]);

        foreach (var id in new[] { team, agent })
        {
            await ada.Client.PutJsonAsync($"/api/profiles/{id}", new { name = "Ignored", bio = "Hello" }, HttpStatusCode.OK);
            (await bob.Client.GetJsonAsync($"/api/profiles/{id}", HttpStatusCode.Forbidden)).Code().Should().Be("insufficient-role");
            (await eve.Client.GetJsonAsync($"/api/profiles/{id}", HttpStatusCode.NotFound)).Code().Should().Be("profile-not-found");
            (await eve.ChangeHandleAsync(id, "eve", HttpStatusCode.NotFound)).Code().Should().Be("profile-not-found");
        }
        await ada.ChangeHandleAsync(agent, "acme-helper");
        await ada.Client.PatchJsonAsync($"/api/workspaces/{team}", new { name = "Acme Inc" }, HttpStatusCode.OK);
        (await ChangesAsync(app)).Events.Select(e => (Short(e), e.GetProperty("profile").Str("name"), e.GetProperty("profile").Str("bio")))
            .Should().Equal(("profile acme-helper", "Helper", "Hello"), ("profile acme", "Acme Inc", "Hello"));

        await ada.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);
        (await ChangesAsync(app)).Events.Select(Short).Should().Equal("profile gone", "profile gone");
        (await ada.Client.PostJsonAsync("/api/workspaces", new { name = "Acme", slug = "acme-bot" }, HttpStatusCode.Conflict)).Code().Should().Be("handle-taken");
        (await KnowAsync(app, team, agent)).Should().BeEmpty();
    }

    /// <summary>What it published stays in the apps, so they still have to know who it was.</summary>
    [Fact]
    public async Task A_removed_agent_keeps_its_profile_until_its_Team_is_deleted()
    {
        await using var factory = Factory();
        var (ada, bob, mod) = (new TestUser(factory, "Ada"), new TestUser(factory, "Bob"), new TestUser(factory, "Mod"));
        await ada.WithHandleAsync();
        var b = await bob.WithHandleAsync();
        await mod.MeAsync();
        var app = Caxadia(factory);
        var team = (await ada.CreateTeamAsync("Acme", "acme")).Str("id");
        var agents = new List<string>();
        foreach (var handle in new[] { "acme-bot", "acme-rude" })
        {
            agents.Add((await AddAgentAsync(app, team, ada, handle)).GetProperty("agent").Str("agentId"));
            await KnowAsync(app, team, b, agents[^1]);
        }
        var agent = agents[0];
        await ada.Client.PutJsonAsync($"/api/profiles/{agent}", new { bio = "Hello" }, HttpStatusCode.OK);
        factory.Time.Advance(TimeSpan.FromMinutes(1));
        await ada.ChangeHandleAsync(agent, "acme-helper");
        await SetAsync(app, b, "follows", agent);
        var (_, start) = await ChangesAsync(app);

        foreach (var id in agents)
            await ada.Client.DeleteAsync($"/api/workspaces/{team}/agents/{id}", HttpStatusCode.NoContent);

        var workspace = await ada.Client.GetJsonAsync($"/api/workspaces/{team}");
        (workspace.GetProperty("agentCount").GetInt32(), workspace.GetProperty("memberCount").GetInt32()).Should().Be((0, 1), "it takes no place");
        (await ChangesAsync(app, start)).Events.Select(Short).Should().BeEquivalentTo("profile acme-helper", "profile acme-rude");
        var card = (await KnowAsync(app, agent)).Single();
        (card.Str("kind"), card.Str("handle"), card.Str("name"), card.Str("bio"), card.Str("teamId")).Should().Be(("agent", "acme-helper", "Helper", "Hello", team));
        card.GetProperty("oldHandles").EnumerateArray().Select(h => h.GetString()).Should().Equal("acme-bot");

        // It does nothing any more, and nobody edits it or gets its handle, not even a new agent of the Team.
        (await SetAsync(app, agent, "follows", b, HttpStatusCode.NotFound)).Code().Should().Be("profile-not-found");
        (await ada.Client.GetJsonAsync($"/api/profiles/{agent}", HttpStatusCode.NotFound)).Code().Should().Be("profile-not-found");
        (await ada.ChangeHandleAsync(agent, "acme-two", HttpStatusCode.NotFound)).Code().Should().Be("profile-not-found");
        (await AddAgentAsync(app, team, ada, "acme-helper", HttpStatusCode.Conflict)).Code().Should().Be("handle-taken");

        // A moderator can still hide it or take parts of it away, and never the Team's.
        await app.PostJsonAsync("/v1/reports", new
        {
            reporter = bob.Sub, category = "spam", item = new { kind = "agent", id = agents[1], version = "1", url = "https://app.caxadia.test/u/acme-rude" }
        }, HttpStatusCode.Created);
        var reported = (await mod.Client.GetJsonAsync("/api/moderation/cases")).GetProperty("items")[0].Str("id");
        await mod.Client.PutJsonAsync($"/api/moderation/cases/{reported}", new { version = "1", hidden = true, reason = "Spam" }, HttpStatusCode.OK);
        await mod.Client.PostJsonAsync($"/api/moderation/profiles/{agent}/clear", new { parts = new[] { "name" }, handles = new[] { "acme-helper", "acme-bot" }, reason = "Rude" }, HttpStatusCode.OK);
        var cards = (await KnowAsync(app, team, agent, agents[1])).ToDictionary(c => c.Str("id"));
        foreach (var part in new[] { "handle", "name" })
            cards[agent].GetProperty(part).ValueKind.Should().Be(JsonValueKind.Null, part);
        cards[agent].GetProperty("oldHandles").GetArrayLength().Should().Be(0);
        cards[agents[1]].GetProperty("hidden").GetBoolean().Should().BeTrue();
        cards[team].Str("handle").Should().Be("acme");

        (_, start) = await ChangesAsync(app);
        await ada.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);
        (await ChangesAsync(app, start)).Events.Select(e => (Short(e), e.Str("profileId")))
            .Should().BeEquivalentTo([("profile gone", team), ("profile gone", agent), ("profile gone", agents[1])]);
        (await KnowAsync(app, team, agent)).Should().BeEmpty();
    }

    [Fact]
    public async Task What_a_profile_says_is_checked()
    {
        await using var factory = Factory();
        var ada = new TestUser(factory, "Ada");
        var id = await ada.WithHandleAsync();
        async Task RefusedAsync(object profile, string code) =>
            (await ada.Client.PutJsonAsync($"/api/profiles/{id}", profile, HttpStatusCode.BadRequest)).Code().Should().Be(code);

        await RefusedAsync(new { name = new string('a', 81) }, "invalid-name");
        await RefusedAsync(new { name = "Two\nlines" }, "invalid-name");
        await RefusedAsync(new { name = "\u202EadA" }, "invalid-name");
        await RefusedAsync(new { bio = new string('a', 501) }, "invalid-bio");
        foreach (var link in new[] { "http://ada.example", "javascript:alert(1)", "https://user@ada.example", "https://localhost", "https://a.example/\nx", "https://a b.example" })
            await RefusedAsync(new { links = new[] { link } }, "invalid-link");
        await RefusedAsync(new { links = Enumerable.Range(0, 5).Select(n => $"https://{n}.example") }, "invalid-link");
    }

    [Fact]
    public async Task A_picture_has_an_address_that_never_changes_and_only_apps_that_know_the_person_can_read_it()
    {
        await using var factory = Factory();
        var ada = new TestUser(factory, "Ada");
        var id = await ada.WithHandleAsync();
        var (app, other) = (Caxadia(factory), Ayrport(factory));
        await KnowAsync(app, id);
        async Task<string?> PictureAsync() => (await KnowAsync(app, id)).Single().GetProperty("picture").GetString();

        foreach (var wrong in new[] { [], Jpeg(width: 512), Jpeg(height: 255), Jpeg(bytes: 61 * 1024), [0x89, 0x50, .. Jpeg()], Jpeg()[..^1] })
            (await ada.Client.PutJsonAsync($"/api/profiles/{id}/picture", new { data = wrong }, HttpStatusCode.BadRequest)).Code().Should().Be("invalid-picture");

        byte[] annotated =
        [
            0xFF, 0xD8, 0xFF, 0xE1, 0, 6, 69, 120, 105, 102, .. Jpeg()[2..^2],
            0xFF, 0xFE, 0, 5, 71, 80, 83, 0xFF, 0xD9
        ];
        var shown = await ada.Client.PutJsonAsync($"/api/profiles/{id}/picture", new { data = annotated }, HttpStatusCode.OK);
        shown.GetProperty("picture").GetBytesFromBase64().Should().Equal(Jpeg());
        var first = await PictureAsync();
        first.Should().StartWith("pic_");
        var response = await app.GetAsync("/v1/pictures/" + first);
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(Jpeg());
        response.Content.Headers.ContentType!.MediaType.Should().Be("image/jpeg");
        response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        response.Headers.CacheControl!.MaxAge.Should().Be(TimeSpan.FromDays(365));
        (await other.GetJsonAsync("/v1/pictures/" + first, HttpStatusCode.NotFound)).Code().Should().Be("picture-not-found");

        await ada.Client.PutJsonAsync($"/api/profiles/{id}/picture", new { data = Jpeg(bytes: 300) }, HttpStatusCode.OK);
        (await PictureAsync()).Should().NotBe(first).And.StartWith("pic_");
        await app.GetJsonAsync("/v1/pictures/" + first, HttpStatusCode.NotFound);
        await ada.Client.DeleteAsync($"/api/profiles/{id}/picture", HttpStatusCode.OK);
        (await PictureAsync()).Should().BeNull();
        await factory.WithScopeAsync(async sp =>
            (await sp.GetRequiredService<AccountsDbContext>().ProfilePictures.CountAsync()).Should().Be(0));
    }

    [Fact]
    public async Task A_follow_counts_in_every_app_that_knows_both()
    {
        await using var factory = Factory();
        var (ada, bob, cy) = (new TestUser(factory, "Ada"), new TestUser(factory, "Bob"), new TestUser(factory, "Cy"));
        var (a, b, c) = (await ada.PersonalIdAsync(), await bob.WithHandleAsync(), await cy.PersonalIdAsync());
        var team = (await bob.CreateTeamAsync("Acme", "acme")).Str("id");
        var (app, other) = (Caxadia(factory), Ayrport(factory));
        var agent = (await AddAgentAsync(app, team, bob, "acme-bot")).GetProperty("agent").Str("agentId");
        async Task RefusedAsync(string source, string target, string code, HttpStatusCode status = HttpStatusCode.NotFound) =>
            (await SetAsync(app, source, "follows", target, status)).Code().Should().Be(code);

        await RefusedAsync(a, b, "profile-not-found");
        await KnowAsync(app, a, b, c, team, agent);
        await RefusedAsync(a, b, "handle-needed", HttpStatusCode.Conflict);
        await ada.ChangeHandleAsync(a, "ada");
        await RefusedAsync(a, a, "own-profile", HttpStatusCode.BadRequest);
        await RefusedAsync(a, c, "profile-not-found");
        await RefusedAsync(team, a, "profile-not-found");
        await RefusedAsync(a, "ws_unknown", "profile-not-found");
        var (_, start) = await ChangesAsync(app);

        await SetAsync(app, a, "follows", b);
        await SetAsync(app, a, "follows", b);
        await SetAsync(app, a, "follows", team);
        await SetAsync(app, agent, "follows", a);
        (await ChangesAsync(app, start)).Events.Select(Short).Should().Equal($"follow {a} {b} on", $"follow {a} {team} on", $"follow {agent} {a} on");
        (await ListAsync(ada, a, "following")).Should().BeEquivalentTo([b, team]);
        (await ListAsync(ada, a, "followers")).Should().Equal(agent);
        (await ListAsync(bob, team, "followers")).Should().Equal(a);

        // Ayrport hears of a follow once it knows both ends, and changes it for everyone.
        await KnowAsync(other, a);
        (await ChangesAsync(other)).Events.Should().OnlyContain(e => e.Str("kind") == "profile");
        await KnowAsync(other, b);
        (await ChangesAsync(other)).Events.Where(e => e.Str("kind") != "profile").Select(Short).Should().Equal($"follow {a} {b} on");
        await EndAsync(other, a, "follows", b);
        await EndAsync(other, a, "follows", b);
        (await ChangesAsync(app, start)).Events.Select(Short).Should().Equal($"follow {a} {team} on", $"follow {agent} {a} on", $"follow {a} {b} off");
        (await other.DeleteAsync($"/v1/profiles/{agent}/follows/{a}", HttpStatusCode.NotFound)).Code().Should()
            .Be("profile-not-found", "it is Caxadia's agent");

        await ada.Client.DeleteAsync($"/api/profiles/{a}/following/{team}", HttpStatusCode.NoContent);
        (await ListAsync(ada, a, "following")).Should().BeEmpty();
        (await bob.Client.GetJsonAsync($"/api/profiles/{team}")).GetProperty("followers").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task A_block_ends_follows_both_ways_and_says_nothing()
    {
        await using var factory = Factory();
        var (ada, bob) = (new TestUser(factory, "Ada"), new TestUser(factory, "Bob"));
        var (a, b) = (await ada.WithHandleAsync(), await bob.PersonalIdAsync());
        var app = Caxadia(factory);
        await KnowAsync(app, a, b);
        await SetAsync(app, b, "blocks", a);
        await EndAsync(app, b, "blocks", a);
        await bob.WithHandleAsync();
        await SetAsync(app, a, "follows", b);
        await SetAsync(app, b, "follows", a);
        var (_, start) = await ChangesAsync(app);

        await SetAsync(app, b, "blocks", a);
        (await ChangesAsync(app, start)).Events.Select(Short).Should().BeEquivalentTo($"follow {a} {b} off", $"follow {b} {a} off", $"block {b} {a} on");
        (await SetAsync(app, a, "follows", b, HttpStatusCode.NotFound)).Code().Should().Be("profile-not-found");
        (await SetAsync(app, b, "follows", a, HttpStatusCode.NotFound)).Code().Should().Be("profile-not-found");
        (await ListAsync(bob, b, "blocked")).Should().Equal(a);
        (await ada.Client.GetJsonAsync($"/api/profiles/{a}")).GetProperty("followers").GetInt32().Should().Be(0);
        (await ada.Client.GetJsonAsync("/api/account/export")).GetRawText().Should().NotContain(b, "nobody finds out who blocks them");

        await bob.Client.DeleteAsync($"/api/profiles/{b}/blocked/{a}", HttpStatusCode.NoContent);
        await SetAsync(app, a, "follows", b);
        (await ListAsync(ada, a, "following")).Should().Equal(b);
    }

    [Fact]
    public async Task Lists_and_changes_come_in_pages()
    {
        await using var factory = Factory();
        var ada = new TestUser(factory, "Ada");
        var a = await ada.WithHandleAsync();
        var app = Caxadia(factory);
        var others = new List<string>();
        foreach (var n in Enumerable.Range(10, 5))
            others.Add(await new TestUser(factory, "User" + n).WithHandleAsync());
        await KnowAsync(app, [a, .. others]);
        foreach (var other in others)
            await SetAsync(app, other, "follows", a);

        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var page = await ada.Client.GetJsonAsync($"/api/profiles/{a}/followers?limit=2" + (cursor is null ? "" : "&cursor=" + cursor));
            ids.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.Str("id")));
            cursor = page.GetProperty("nextCursor").GetString();
        } while (cursor is not null);
        ids.Should().BeEquivalentTo(others).And.OnlyHaveUniqueItems();
        await ada.Client.GetJsonAsync($"/api/profiles/{a}/followers?cursor=x", HttpStatusCode.BadRequest);

        var all = (await ChangesAsync(app)).Events.Select(Short).ToList();
        var paged = new List<string>();
        for (long after = 0; await ChangesAsync(app, after, 4) is var (events, next) && next > after; after = next)
            paged.AddRange(events.Select(Short));
        paged.Should().Equal(all).And.HaveCount(11);
        foreach (var wrong in new[] { "after=-1", "limit=0", "limit=101" })
            await app.GetJsonAsync("/v1/profile-changes?" + wrong, HttpStatusCode.BadRequest);
        await app.PostJsonAsync("/v1/profiles", new { ids = Enumerable.Range(0, 101).Select(n => "ws_" + n) }, HttpStatusCode.BadRequest);
        await app.PostJsonAsync("/v1/profiles", new { }, HttpStatusCode.BadRequest);
        (await ada.Client.GetAsync("/v1/profile-changes")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "that is for the apps");
    }

    [Fact]
    public async Task A_new_follower_is_told_at_most_once_a_day()
    {
        var sender = new RecordingEmailSender();
        await using var factory = Factory(sender);
        var people = new[] { "Ada", "Bob", "Cyd" }.Select(n => new TestUser(factory, n)).ToArray();
        var ids = new List<string>();
        foreach (var person in people)
            ids.Add(await person.WithHandleAsync());
        var app = Caxadia(factory);
        await KnowAsync(app, [.. ids]);
        async Task<string[]> SentAsync()
        {
            sender.AppEmails.Clear();
            await factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new SendNotificationEmailsCommand()));
            return sender.AppEmails.Select(e => $"{e.To}: {e.Content.Subject}").ToArray();
        }

        await SetAsync(app, ids[1], "follows", ids[0]);
        (await SentAsync()).Should().Equal("ada@example.com: @bob follows you now");
        sender.AppEmails.Single().ProductName.Should().BeNull();
        sender.AppEmails.Single().Content.Action!.Url.Should().Be($"{AccountsApiFactory.PublicUrl}/profiles/{ids[0]}");
        await EndAsync(app, ids[1], "follows", ids[0]);
        await SetAsync(app, ids[1], "follows", ids[0]);
        await SetAsync(app, ids[2], "follows", ids[0]);
        (await SentAsync()).Should().BeEmpty();
        factory.Time.Advance(TimeSpan.FromDays(1));
        await EndAsync(app, ids[2], "follows", ids[0]);
        await SetAsync(app, ids[2], "follows", ids[0]);
        (await SentAsync()).Should().Equal("ada@example.com: @cyd follows you now");
    }

    [Fact]
    public async Task A_moderator_hides_a_profile_or_takes_parts_of_it_away()
    {
        var sender = new RecordingEmailSender();
        await using var factory = Factory(sender);
        var (ada, bob, mod) = (new TestUser(factory, "Ada"), new TestUser(factory, "Bob"), new TestUser(factory, "Mod"));
        var (a, b, m) = (await ada.WithHandleAsync("rude-word"), await bob.WithHandleAsync(), await mod.WithHandleAsync());
        var app = Caxadia(factory);
        await KnowAsync(app, a, b, m);
        await ada.Client.PutJsonAsync($"/api/profiles/{a}", new { name = "Ada", bio = "Buy this", links = new[] { "https://spam.example" } }, HttpStatusCode.OK);
        await ada.Client.PutJsonAsync($"/api/profiles/{a}/picture", new { data = Jpeg() }, HttpStatusCode.OK);
        object Clear(params string[] parts) => new { parts, handles = Array.Empty<string>(), reason = "Against the rules" };

        (await bob.Client.PostJsonAsync($"/api/moderation/profiles/{a}/clear", Clear("bio"), HttpStatusCode.Forbidden)).Code().Should().NotBeEmpty();
        await bob.Client.GetJsonAsync($"/api/moderation/profiles/{a}", HttpStatusCode.Forbidden);
        (await mod.Client.PostJsonAsync($"/api/moderation/profiles/{m}/clear", Clear("bio"), HttpStatusCode.Forbidden)).Code().Should().Be("own-content");
        await mod.Client.PostJsonAsync($"/api/moderation/profiles/{a}/clear", Clear(), HttpStatusCode.BadRequest);
        (await mod.Client.GetJsonAsync($"/api/moderation/profiles/{a}")).Str("bio").Should().Be("Buy this");

        (await mod.SignedInAt(null).PostJsonAsync($"/api/moderation/profiles/{a}/clear", Clear("bio"), HttpStatusCode.Forbidden))
            .Code().Should().Be("sign-in-needed");
        var left = await mod.Client.PostJsonAsync($"/api/moderation/profiles/{a}/clear",
            new { parts = new[] { "bio", "links", "picture" }, handles = new[] { "rude-word" }, reason = "Against the rules" }, HttpStatusCode.OK);
        var action = await factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().ProfileClearances.SingleAsync());
        action.ProfileId.Should().Be(a);
        action.ModeratorAccountId.Should().NotBeNull();
        action.Reason.Should().Be("Against the rules");
        action.HandlesRemoved.Should().Be(1);
        action.Parts.Should().Contain("Bio");
        left.Str("name").Should().Be("Ada");
        foreach (var gone in new[] { "handle", "bio", "picture" })
            left.GetProperty(gone).ValueKind.Should().Be(JsonValueKind.Null, gone);
        left.GetProperty("links").GetArrayLength().Should().Be(0);
        (await ada.MeAsync()).GetProperty("workspaces")[0].Str("slug").Should().StartWith("personal-");
        await factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new SendNotificationEmailsCommand()));
        var email = sender.AppEmails.Should().ContainSingle().Subject;
        (email.To, email.Content.Subject).Should().Be((ada.Email, "Your profile was changed by a moderator"));
        AppEmailMessage.Text(email).Should().Contain("Removed: @rude-word, picture, bio, links.").And.Contain("Against the rules");

        // The handle is nobody's, and Ada can choose another one right away.
        (await ada.ChangeHandleAsync(a, "rude-word", HttpStatusCode.Conflict)).Code().Should().Be("handle-taken");
        await ada.ChangeHandleAsync(a, "ada");
        var (_, start) = await ChangesAsync(app);

        await mod.Client.PutJsonAsync($"/api/moderation/profiles/{a}", new { hidden = true, reason = "Spam" }, HttpStatusCode.OK);
        (await ChangesAsync(app, start)).Events.Single().GetProperty("profile").GetProperty("hidden").GetBoolean().Should().BeTrue();
        (await SetAsync(app, b, "follows", a, HttpStatusCode.NotFound)).Code().Should().Be("profile-not-found");
        (await SetAsync(app, a, "follows", b, HttpStatusCode.Forbidden)).Code().Should().Be("profile-hidden");
        (await ada.Client.GetJsonAsync($"/api/profiles/{a}")).GetProperty("hidden").GetBoolean().Should().BeTrue();
        await bob.Client.GetJsonAsync($"/api/handles/ada?profileId={a}", HttpStatusCode.NotFound);
        await ada.Client.PostJsonAsync("/api/workspaces", new { name = "New" }, HttpStatusCode.Forbidden);
        await ada.ChangeHandleAsync(a, "fresh", HttpStatusCode.Forbidden);
        await ada.Client.PutJsonAsync($"/api/profiles/{a}", new { name = "Fresh", links = Array.Empty<string>() }, HttpStatusCode.Forbidden);
        await ada.Client.PutJsonAsync($"/api/profiles/{a}/picture", new { data = Jpeg() }, HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_moderator_takes_back_an_earlier_handle_and_the_new_one_stays()
    {
        await using var factory = Factory();
        var (ada, bob, mod) = (new TestUser(factory, "Ada"), new TestUser(factory, "Bob"), new TestUser(factory, "Mod"));
        var (a, b) = (await ada.WithHandleAsync("rude-word"), await bob.WithHandleAsync());
        await ada.ChangeHandleAsync(a, "ada");
        var app = Caxadia(factory);
        (await KnowAsync(app, a)).Single().GetProperty("oldHandles").EnumerateArray().Select(h => h.GetString()).Should().Equal("rude-word");

        var seen = await mod.Client.GetJsonAsync($"/api/moderation/profiles/{a}");
        (seen.Str("handle"), seen.GetProperty("oldHandles")[0].GetString()).Should().Be(("ada", "rude-word"));
        var left = await mod.Client.PostJsonAsync($"/api/moderation/profiles/{a}/clear", new { handles = new[] { "rude-word", "bob" }, reason = "Rude" }, HttpStatusCode.OK);
        (left.Str("handle"), left.GetProperty("oldHandles").GetArrayLength()).Should().Be(("ada", 0));

        (await KnowAsync(app, a)).Single().GetProperty("oldHandles").GetArrayLength().Should().Be(0);
        (await bob.Client.GetJsonAsync($"/api/profiles/{b}")).Str("handle").Should().Be("bob", "it is someone else's");
        (await bob.Client.GetJsonAsync("/api/handles/rude-word")).GetProperty("available").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_blocked_or_hidden_Team_takes_its_agents_along()
    {
        await using var factory = Factory();
        var (ada, bob, mod) = (new TestUser(factory, "Ada"), new TestUser(factory, "Bob"), new TestUser(factory, "Mod"));
        var (b, team) = (await bob.WithHandleAsync(), (await ada.CreateTeamAsync("Acme", "acme")).Str("id"));
        await ada.MeAsync();
        await mod.MeAsync();
        var app = Caxadia(factory);
        var agent = (await AddAgentAsync(app, team, ada, "acme-bot")).GetProperty("agent").Str("agentId");
        var second = (await AddAgentAsync(app, team, ada, "acme-two")).GetProperty("agent").Str("agentId");
        await KnowAsync(app, b, team, agent, second);
        await SetAsync(app, agent, "follows", b);
        await SetAsync(app, b, "follows", agent);
        await SetAsync(app, b, "follows", team);

        // A block on one agent is only about that one.
        await SetAsync(app, b, "blocks", second);
        (await ListAsync(bob, b, "following")).Should().BeEquivalentTo(agent, team);

        await SetAsync(app, b, "blocks", team);
        (await ListAsync(bob, b, "following")).Should().BeEmpty();
        (await ListAsync(bob, b, "followers")).Should().BeEmpty();
        (await SetAsync(app, agent, "follows", b, HttpStatusCode.NotFound)).Code().Should().Be("profile-not-found");
        (await SetAsync(app, b, "follows", agent, HttpStatusCode.NotFound)).Code().Should().Be("profile-not-found");
        await EndAsync(app, b, "blocks", team);
        await SetAsync(app, agent, "follows", b);
        await EndAsync(app, agent, "follows", b);

        await mod.Client.PutJsonAsync($"/api/moderation/profiles/{team}", new { hidden = true, reason = "Spam" }, HttpStatusCode.OK);
        (await AddAgentAsync(app, team, ada, "acme-bot", HttpStatusCode.Forbidden)).Code().Should().Be("profile-hidden");
        (await AddAgentAsync(app, team, ada, "new-bot", HttpStatusCode.Forbidden)).Code().Should().Be("profile-hidden");
        await ada.ChangeHandleAsync(agent, "fresh-bot", HttpStatusCode.Forbidden);
        (await SetAsync(app, agent, "follows", b, HttpStatusCode.Forbidden)).Code().Should().Be("profile-hidden");
        (await SetAsync(app, b, "follows", agent, HttpStatusCode.NotFound)).Code().Should().Be("profile-not-found");
    }

    [Fact]
    public async Task Leaving_takes_the_profile_along_and_keeps_only_a_hash_of_the_handle()
    {
        await using var factory = Factory();
        var (ada, bob) = (new TestUser(factory, "Ada"), new TestUser(factory, "Bob"));
        var (a, b) = (await ada.WithHandleAsync(), await bob.WithHandleAsync());
        await ada.ChangeHandleAsync(a, "countess");
        var app = Caxadia(factory);
        await KnowAsync(app, a, b);
        await ada.Client.PutJsonAsync($"/api/profiles/{a}/picture", new { data = Jpeg() }, HttpStatusCode.OK);
        await SetAsync(app, a, "follows", b);
        await SetAsync(app, b, "follows", a);
        await SetAsync(app, a, "blocks", b);

        var exported = (await ada.Client.GetJsonAsync("/api/account/export")).GetProperty("profile");
        exported.Str("handle").Should().Be("countess");
        exported.GetProperty("handles").EnumerateArray().Select(h => h.Str("handle")).Should().BeEquivalentTo("ada", "countess");
        exported.GetProperty("pictureJpeg").GetBytesFromBase64().Should().Equal(Jpeg());
        exported.GetProperty("knownToApps").EnumerateArray().Select(p => p.GetString()).Should().Equal("caxadia");
        exported.GetProperty("follows").GetArrayLength().Should().Be(0);
        exported.GetProperty("blocks").EnumerateArray().Select(r => (r.Str("id"), r.Str("handle"))).Should().Equal((b, "bob"));

        await ada.Client.PostJsonAsync("/api/account/delete", new { confirmation = ada.Email }, HttpStatusCode.NoContent);

        (await ChangesAsync(app)).Events.Select(Short).Should().Equal("profile bob", "profile gone");
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            (await db.Profiles.Select(p => p.Id).ToListAsync()).Should().Equal(b);
            (await db.ProfilePictures.AnyAsync() || await db.ProfileRelations.AnyAsync()).Should().BeFalse();
            var hashes = sp.GetRequiredService<PrivacyHashes>();
            (await db.Handles.Where(h => h.ProfileId == null).Select(h => h.Name).ToListAsync())
                .Should().BeEquivalentTo(hashes.Handle("ada")[0], hashes.Handle("countess")[0]);
            (await db.WorkspaceActivities.AnyAsync(x => x.From == "ada" || x.To == "ada" || x.To == "countess")).Should().BeFalse();
        });
        foreach (var handle in new[] { "ada", "countess" })
            (await bob.ChangeHandleAsync(b, handle, HttpStatusCode.Conflict)).Code().Should().Be("handle-taken");

        // The apps have time to hear of it.
        async Task PruneAsync(TimeSpan wait)
        {
            factory.Time.Advance(wait);
            await factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new PruneProfileChangesCommand()));
        }
        await PruneAsync(ProfileChange.GoneRetention);
        (await ChangesAsync(app)).Events.Should().HaveCount(2);
        await PruneAsync(TimeSpan.FromMinutes(1));
        (await ChangesAsync(app)).Events.Select(Short).Should().Equal("profile bob");
        await factory.WithScopeAsync(async sp =>
            (await sp.GetRequiredService<AccountsDbContext>().ProfileReaders.Select(r => r.ProfileId).ToListAsync()).Should().Equal(b));
    }

    [PostgresFact]
    public async Task Everything_at_once_on_postgres_gives_a_handle_to_one_and_ids_that_follow_the_commits()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(Settings, postgresConnectionString: database.ConnectionString);
        var people = Enumerable.Range(1, 6).Select(n => new TestUser(factory, "Person" + n)).ToArray();
        var ids = new List<string>();
        foreach (var person in people)
            ids.Add(await person.PersonalIdAsync());
        var app = Caxadia(factory);
        await Task.WhenAll(ids.Select(id => KnowAsync(app, id)).Append(KnowAsync(app, [.. ids])));

        var answers = await Task.WhenAll(people.Select((p, i) => p.Client.PutAsJsonAsync($"/api/profiles/{ids[i]}/handle", new { handle = "wanted" })));
        answers.Select(a => a.StatusCode).Should().ContainSingle(s => s == HttpStatusCode.OK);
        answers.Where(a => a.StatusCode != HttpStatusCode.OK).Should().OnlyContain(a => a.StatusCode == HttpStatusCode.Conflict);
        await Task.WhenAll(people.Select((p, i) => answers[i].IsSuccessStatusCode ? Task.CompletedTask : p.ChangeHandleAsync(ids[i], "person-" + i)));

        var pairs = ids.SelectMany(a => ids.Where(b => b != a).Select(b => (a, b))).ToArray();
        await Task.WhenAll(pairs.Select(p => SetAsync(app, p.a, "follows", p.b)).Concat(people.Select((p, i) =>
            p.Client.PutJsonAsync($"/api/profiles/{ids[i]}", new { bio = "Hello" }, HttpStatusCode.OK))));
        var (events, next) = await ChangesAsync(app);
        events.Should().HaveCount(36);
        events.Select(e => e.GetProperty("id").GetInt64()).Should().BeInAscendingOrder();
        events[^1].GetProperty("id").GetInt64().Should().Be(next);

        // Blocks and an account that goes, together: everyone blocks the first, who leaves.
        await Task.WhenAll([.. ids[1..].Select(id => SetAsync(app, id, "blocks", ids[2] == id ? ids[1] : ids[2])),
            people[0].Client.PostJsonAsync("/api/account/delete", new { confirmation = people[0].Email }, HttpStatusCode.NoContent)]);
        (events, _) = await ChangesAsync(app, next);
        events.Where(e => e.Str("kind") == "profile").Select(Short).Should().Equal("profile gone");
        events.Count(e => e.Str("kind") == "block").Should().Be(5);
        (await database.ScalarAsync("SELECT count(*) FROM \"ProfileRelations\" WHERE \"Kind\" = 'Follow'")).Should().Be(12);
        (await database.ScalarAsync("SELECT count(*) FROM \"Handles\" WHERE \"ProfileId\" IS NULL")).Should().Be(1);
        (await people[1].Client.GetJsonAsync("/api/account/export")).GetProperty("profile").GetProperty("blocks").GetArrayLength().Should().Be(1);
    }
}
