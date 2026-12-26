using System.Net;
using System.Text.Json;
using Accounts.Application.Email;
using Accounts.Application.Moderation;
using Accounts.Application.Notifications;
using Accounts.Domain.Accounts;
using Accounts.Infrastructure.Email;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

/// <summary>
/// Reports and moderation (saas-design.md 12.18): the apps' two calls, the moderators' list and decisions, "Decisions about
/// your content", and what goes when the copy gets old or the author leaves.
/// </summary>
public sealed class ReportTests
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    private static readonly Dictionary<string, string?> Settings = new()
    {
        ["App:ProductLinks:caxadia:AppUrl"] = "https://app.caxadia.test",
        ["App:ProductLinks:ayrport:AppUrl"] = "https://app.ayrport.test/",
        ["Operator:Subjects:0"] = "sub-mod",
        ["Operator:Subjects:1"] = "sub-mod2"
    };

    private static AccountsApiFactory Factory() => new(Settings, AccountsApiFactory.FreeMemberLimit(10));

    private static HttpClient Caxadia(AccountsApiFactory factory) =>
        factory.ClientFor(TestTokens.Service("caxadia-service"));

    private static HttpClient Ayrport(AccountsApiFactory factory) =>
        factory.ClientFor(TestTokens.Service("ayrport-service"));

    private static object Post(TestUser author, string id = "post-1", string version = "1", object[]? images = null) => new
    {
        kind = "post", id, version, author = new { sub = author.Sub }, url = "https://app.caxadia.test/p/" + id,
        text = $"Text {version} <b>of</b> {id}", images
    };

    private static object Profile(string workspaceId, string app = "caxadia") => new
    {
        kind = "profile", id = workspaceId, version = "1", url = $"https://app.{app}.test/u/1", title = "A profile"
    };

    private static Task<JsonElement> ReportAsync(
        HttpClient app, TestUser reporter, object item, HttpStatusCode expected = HttpStatusCode.Created, string category = "spam",
        string? reason = null) =>
        app.PostJsonAsync("/v1/reports", new { reporter = reporter.Sub, category, reason, item }, expected);

    /// <summary>People with accounts, in order: the author, the moderator, then the others.</summary>
    private static async Task<TestUser[]> PeopleAsync(AccountsApiFactory factory, params string[] others)
    {
        var people = new[] { "Author", "Mod" }.Concat(others).Select(n => new TestUser(factory, n)).ToArray();
        foreach (var person in people)
            await person.MeAsync();
        return people;
    }

    private static async Task<string> PersonalAsync(TestUser user) =>
        (await user.MeAsync()).GetProperty("workspaces").EnumerateArray().First(w => w.Str("kind") == "personal").Str("id");

    private static async Task<JsonElement[]> EventsAsync(HttpClient app, long after = 0) =>
        (await app.GetJsonAsync($"/v1/report-decisions?after={after}")).GetProperty("events").EnumerateArray().ToArray();

    private static async Task<JsonElement[]> ItemsAsync(TestUser user, string url) =>
        (await user.Client.GetJsonAsync(url)).GetProperty("items").EnumerateArray().ToArray();

    private static async Task<string> OnlyCaseAsync(TestUser mod) =>
        (await ItemsAsync(mod, "/api/moderation/cases")).Should().ContainSingle().Subject.Str("id");

    /// <summary>Decides about the copy that the case shows now, or about an earlier <paramref name="version"/>.</summary>
    private static async Task<JsonElement> DecideAsync(
        TestUser mod, string caseId, bool hidden, string reason = "Because", HttpStatusCode expected = HttpStatusCode.OK, string? version = null)
    {
        version ??= (await mod.Client.GetJsonAsync($"/api/moderation/cases/{caseId}")).Str("version");
        return await mod.Client.PutJsonAsync($"/api/moderation/cases/{caseId}", new { version, hidden, reason }, expected);
    }

    private static Task<int> RemindAsync(AccountsApiFactory factory) =>
        factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new RemindModeratorsCommand()));

    [Fact]
    public async Task Three_people_hide_a_post_and_a_moderator_shows_it_again()
    {
        await using var factory = Factory();
        var people = await PeopleAsync(factory, "Ada", "Bob", "Cy", "Dan");
        var (author, mod) = (people[0], people[1]);
        var app = Caxadia(factory);

        var first = await ReportAsync(app, people[2], Post(author, images: [new { type = "image/png", data = Png }]), reason: "Look");
        first.Str("id").Should().StartWith("rep_");
        (await ReportAsync(app, people[2], Post(author), HttpStatusCode.OK)).Str("id").Should().Be(first.Str("id"));
        await ReportAsync(app, people[3], Post(author));
        (await EventsAsync(app)).Should().BeEmpty();
        await ReportAsync(app, people[4], Post(author), category: "harassment");

        var hidden = (await EventsAsync(app)).Should().ContainSingle().Subject;
        (hidden.Str("kind"), hidden.Str("itemId"), hidden.GetProperty("hidden").GetBoolean()).Should().Be(("post", "post-1", true));
        hidden.TryGetProperty("sub", out _).Should().BeFalse("only a person's profile has one");
        (await EventsAsync(Ayrport(factory))).Should().BeEmpty("the post isn't Ayrport's");

        var waiting = (await ItemsAsync(mod, "/api/moderation/cases")).Should().ContainSingle().Subject;
        (waiting.Str("state"), waiting.GetProperty("hidden").GetBoolean(), waiting.GetProperty("reports").GetInt32(),
            waiting.GetProperty("author").Str("name")).Should().Be(("open", true, 3, "Author"));
        var opened = await mod.Client.GetJsonAsync("/api/moderation/cases/" + waiting.Str("id"));
        opened.Str("text").Should().Be("Text 1 <b>of</b> post-1");
        opened.GetProperty("images")[0].Str("data").Should().Be(Png);
        opened.GetProperty("canDecide").GetBoolean().Should().BeTrue();
        opened.GetProperty("reports").EnumerateArray().Select(r => (r.Str("reporterName"), r.Str("category")))
            .Should().BeEquivalentTo([("Ada", "spam"), ("Bob", "spam"), ("Cy", "harassment")]);

        var decided = await DecideAsync(mod, waiting.Str("id"), hidden: false, "This is fine");
        decided.Str("state").Should().Be("closed");
        decided.GetProperty("decisions").EnumerateArray().Select(d => d.GetProperty("moderator").GetString()).Should().Equal("Mod", null);
        (await EventsAsync(app, hidden.GetProperty("id").GetInt64())).Single().GetProperty("hidden").GetBoolean().Should().BeFalse();
        (await ItemsAsync(mod, "/api/moderation/cases")).Should().BeEmpty();
        (await ItemsAsync(mod, "/api/moderation/cases?closed=true")).Should().ContainSingle();
        (await DecideAsync(mod, waiting.Str("id"), hidden: false, expected: HttpStatusCode.Conflict)).Code().Should().Be("already-decided");

        await ReportAsync(app, people[5], Post(author));
        (await OnlyCaseAsync(mod)).Should().Be(waiting.Str("id"), "one case per item");
    }

    [Fact]
    public async Task A_decision_is_only_about_the_copy_that_the_moderator_saw()
    {
        await using var factory = Factory();
        var people = await PeopleAsync(factory, "Ada", "Bob", "Cy", "Dan");
        var (author, mod) = (people[0], people[1]);
        var app = Caxadia(factory);
        await ReportAsync(app, people[2], Post(author));
        var id = await OnlyCaseAsync(mod);
        // Edited and reported again while the page is open.
        await ReportAsync(app, people[3], Post(author, version: "2"));

        (await DecideAsync(mod, id, hidden: false, expected: HttpStatusCode.Conflict, version: "1")).Code().Should().Be("case-changed");
        await mod.Client.PutJsonAsync($"/api/moderation/cases/{id}", new { hidden = false, reason = "No version" }, HttpStatusCode.BadRequest);
        (await mod.Client.GetJsonAsync("/api/moderation/cases/" + id)).Str("state").Should().Be("open");

        // Another report on the same copy changes nothing about it.
        await ReportAsync(app, people[4], Post(author, version: "2"));
        (await DecideAsync(mod, id, hidden: true, expected: HttpStatusCode.OK, version: "2")).Str("state").Should().Be("closed");
    }

    [Fact]
    public async Task The_author_sees_the_decisions_and_can_appeal_once()
    {
        await using var factory = Factory();
        var people = await PeopleAsync(factory, "Ada");
        var (author, mod, ada) = (people[0], people[1], people[2]);
        var app = Caxadia(factory);
        await ReportAsync(app, ada, Post(author), reason: "I know this person");
        var id = await OnlyCaseAsync(mod);
        await DecideAsync(mod, id, hidden: false, "Nothing wrong");
        (await ItemsAsync(author, "/api/decisions")).Should().BeEmpty("nobody told the author about the report");

        await DecideAsync(mod, id, hidden: true, "Second thoughts");
        var page = await author.Client.GetJsonAsync("/api/decisions");
        var decision = page.GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        (decision.Str("product"), decision.Str("kind"), decision.Str("reason"), decision.GetProperty("automatic").GetBoolean(),
            decision.GetProperty("team").GetString()).Should().Be(("caxadia", "post", "Second thoughts", false, null));
        decision.GetProperty("appealUntil").GetDateTime().Should().Be(factory.Time.GetUtcNow().UtcDateTime.AddDays(30));
        page.GetRawText().Should().NotContain("Ada").And.NotContain("I know this person");

        var appeal = $"/api/decisions/{decision.GetProperty("id").GetInt64()}/appeal";
        (await ada.Client.PostJsonAsync(appeal, new { text = "Me too" }, HttpStatusCode.NotFound)).Code().Should().Be("decision-not-found");
        await author.Client.PostJsonAsync(appeal, new { text = "It was a joke" }, HttpStatusCode.NoContent);
        (await author.Client.PostJsonAsync(appeal, new { text = "Again" }, HttpStatusCode.Conflict)).Code().Should().Be("appeal-closed");

        (await ItemsAsync(mod, "/api/moderation/cases")).Single().Str("state").Should().Be("appealed");
        var answered = await DecideAsync(mod, id, hidden: true, "Still not funny");
        answered.GetProperty("decisions")[1].GetProperty("appeal").Str("text").Should().Be("It was a joke");
        (await ItemsAsync(author, "/api/decisions")).Select(d => d.GetProperty("appealUntil").ValueKind)
            .Should().AllBeEquivalentTo(JsonValueKind.Null, "the answer is final");
    }

    [Fact]
    public async Task A_teams_owners_and_admins_see_its_decisions_and_no_member_moderates_them()
    {
        await using var factory = Factory();
        var people = await PeopleAsync(factory, "Ada", "Bob", "Mod2");
        var (author, mod, ada, bob) = (people[0], people[1], people[2], people[3]);
        var team = (await author.CreateTeamAsync("Acme", "acme")).Str("id");
        await author.AddMemberAsync(team, ada);
        await author.AddMemberAsync(team, mod);
        var app = Ayrport(factory);
        var title = new
        {
            kind = "title", id = "t1", version = "1.0", author = new { workspaceId = team }, url = "https://app.ayrport.test/t/1", title = "Game"
        };
        (await ReportAsync(app, ada, title, HttpStatusCode.BadRequest)).Code().Should().Be("own-content");
        await ReportAsync(app, bob, title);

        var id = await OnlyCaseAsync(mod);
        (await mod.Client.GetJsonAsync("/api/moderation/cases/" + id)).GetProperty("canDecide").GetBoolean().Should().BeFalse();
        (await DecideAsync(mod, id, hidden: true, expected: HttpStatusCode.Forbidden)).Code().Should().Be("own-content");

        await mod.Client.PostAsync($"/api/workspaces/{team}/leave", null);
        await DecideAsync(mod, id, hidden: true);
        (await ItemsAsync(author, "/api/decisions")).Single().Str("team").Should().Be("Acme");
        (await ItemsAsync(ada, "/api/decisions")).Should().BeEmpty("a Member doesn't manage the team");
    }

    [Fact]
    public async Task Suspending_a_person_reaches_every_app_and_operators_cant_be_suspended()
    {
        await using var factory = Factory();
        var people = await PeopleAsync(factory, "Ada", "Bob", "Cy");
        var (author, mod) = (people[0], people[1]);
        var personal = await PersonalAsync(author);
        await ReportAsync(Caxadia(factory), people[2], Profile(personal));
        await ReportAsync(Caxadia(factory), people[3], Profile(personal));
        await ReportAsync(Ayrport(factory), people[4], Profile(personal, "ayrport"));
        (await EventsAsync(Ayrport(factory))).Should().BeEmpty("a profile waits for a moderator");
        (await ItemsAsync(mod, "/api/moderation/cases")).Single().Str("product").Should().Be("accounts");

        var suspended = await mod.Client.PutJsonAsync($"/api/moderation/profiles/{personal}", new { hidden = true, reason = "Spam" }, HttpStatusCode.OK);
        (suspended.GetProperty("authorHidden").GetBoolean(), suspended.Str("state")).Should().Be((true, "closed"));
        foreach (var client in new[] { Caxadia(factory), Ayrport(factory) })
        {
            var hidden = (await EventsAsync(client)).Should().ContainSingle().Subject;
            (hidden.Str("kind"), hidden.Str("itemId"), hidden.Str("sub")).Should().Be(("profile", personal, author.Sub));
        }

        (await author.Client.PostJsonAsync("/api/workspaces", new { name = "Acme", slug = "acme" },
            HttpStatusCode.Forbidden)).Code().Should().Be("profile-hidden");

        // A different person can create the team. Its suspension needs no report and has no person's subject.
        var team = (await people[2].CreateTeamAsync("Acme", "acme")).Str("id");
        await mod.Client.PutJsonAsync($"/api/moderation/profiles/{team}", new { hidden = true, reason = "Spam" }, HttpStatusCode.OK);
        (await EventsAsync(Caxadia(factory)))[^1].TryGetProperty("sub", out _).Should().BeFalse();

        await using var other = new AccountsApiFactory(new Dictionary<string, string?>(Settings) { ["Operator:Subjects:1"] = "sub-author" });
        var operators = await PeopleAsync(other);
        (await operators[1].Client.PutJsonAsync($"/api/moderation/profiles/{await PersonalAsync(operators[0])}",
            new { hidden = true, reason = "Spam" }, HttpStatusCode.Conflict)).Code().Should().Be("operator-account");
        (await operators[1].Client.PutJsonAsync($"/api/moderation/profiles/{await PersonalAsync(operators[1])}",
            new { hidden = true, reason = "Spam" }, HttpStatusCode.Forbidden)).Code().Should().Be("own-content");
    }

    [Fact]
    public async Task An_agent_is_its_teams()
    {
        await using var factory = new AccountsApiFactory(Settings, services =>
        {
            AccountsApiFactory.FreeMemberLimit(10)(services);
            AccountsApiFactory.Catalog(c => (c.Products["caxadia"].Tiers["free"].Features ??= []).Add("agent_members"))(services);
        });
        var people = await PeopleAsync(factory, "Ada");
        var team = (await people[0].CreateTeamAsync("Acme", "acme")).Str("id");
        var agent = (await Caxadia(factory).PostJsonAsync($"/v1/workspaces/{team}/agents",
            new { product = "caxadia", actorSub = people[0].Sub, agentRef = "scout", name = "Scout", role = "viewer" }, HttpStatusCode.Created))
            .GetProperty("agent").Str("agentId");
        var item = new { kind = "agent", id = agent, version = "1", url = "https://app.caxadia.test/a/1", title = "Scout" };

        (await ReportAsync(Caxadia(factory), people[0], item, HttpStatusCode.BadRequest)).Code().Should().Be("own-content");
        await ReportAsync(Caxadia(factory), people[2], item);
        (await ReportAsync(Ayrport(factory), people[2],
                new { kind = "agent", id = agent, version = "1", url = "https://app.ayrport.test/a/1" }, HttpStatusCode.BadRequest))
            .Code().Should().Be("unknown-person", "it isn't Ayrport's agent");
        (await ItemsAsync(people[1], "/api/moderation/cases")).Single().GetProperty("author").Str("workspaceId").Should().Be(team);
    }

    [Fact]
    public async Task Refuses_what_no_app_should_send()
    {
        await using var factory = Factory();
        var people = await PeopleAsync(factory, "Ada");
        var (author, ada) = (people[0], people[2]);
        var app = Caxadia(factory);
        async Task<string> CodeAsync(object item, string category = "spam", TestUser? reporter = null) =>
            (await ReportAsync(app, reporter ?? ada, item, HttpStatusCode.BadRequest, category)).Code();

        (await CodeAsync(Post(author), reporter: author)).Should().Be("own-content");
        (await CodeAsync(Post(author), reporter: new TestUser(factory, "Nobody"))).Should().Be("unknown-person");
        (await CodeAsync(Post(new TestUser(factory, "Nobody")))).Should().Be("unknown-person");
        (await CodeAsync(Post(author), category: "other")).Should().Be("validation", "it needs a reason");
        var url = "https://app.caxadia.test/p/1";
        foreach (var item in new object[]
                 {
                     new { kind = "Post", id = "1", version = "1", url, author = new { sub = author.Sub } },
                     new { kind = "post", id = "1", version = "1", url = "https://app.ayrport.test/p/1", author = new { sub = author.Sub } },
                     new { kind = "post", id = "1", version = "1", url = "https://app.caxadia.test.evil.test/", author = new { sub = author.Sub } },
                     new { kind = "post", id = "1", version = "1", url },
                     new { kind = "post", id = "1", version = "1", url, author = new { sub = author.Sub, workspaceId = "ws_1" } },
                     new { kind = "post", id = "1", version = "1", url, author = new { sub = author.Sub }, text = new string('a', 10_001) },
                     Post(author, images: [new { type = "image/svg+xml", data = "PHN2Zy8+" }]),
                     Post(author, images: Enumerable.Repeat<object>(new { type = "image/png", data = Png }, 5).ToArray()),
                 })
            (await CodeAsync(item)).Should().Be("validation");

        (await ada.Client.PostJsonAsync("/v1/reports", new { }, HttpStatusCode.Unauthorized)).Should().NotBeNull();
        (await factory.ClientFor(TestTokens.Service("other-service")).GetJsonAsync("/v1/report-decisions", HttpStatusCode.Forbidden))
            .Code().Should().Be("unknown-client");
        (await app.GetJsonAsync("/v1/report-decisions?limit=101", HttpStatusCode.BadRequest)).Code().Should().Be("validation");
        (await ada.Client.GetJsonAsync("/api/moderation/cases", HttpStatusCode.Forbidden)).Code().Should().Be("operator-required");
        (await ada.Client.PutJsonAsync("/api/moderation/cases/cas_1", new { version = "1", hidden = true, reason = "x" }, HttpStatusCode.Forbidden))
            .Code().Should().Be("operator-required");
    }

    [Fact]
    public async Task A_person_sends_twenty_reports_a_day()
    {
        await using var factory = Factory();
        var people = await PeopleAsync(factory, "Ada");
        var app = Caxadia(factory);
        for (var i = 0; i < 20; i++)
            await ReportAsync(app, people[2], Post(people[0], "post-" + i));
        (await ReportAsync(app, people[2], Post(people[0], "post-20"), HttpStatusCode.TooManyRequests)).Code().Should().Be("too-many-reports");
        await ReportAsync(app, people[2], Post(people[0], "post-1"), HttpStatusCode.OK);

        factory.Time.Advance(TimeSpan.FromHours(25));
        await ReportAsync(app, people[2], Post(people[0], "post-20"));

        // The list goes on where a page ended.
        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var page = await people[1].Client.GetJsonAsync("/api/moderation/cases?limit=8" + (cursor is null ? "" : "&cursor=" + cursor));
            ids.AddRange(page.GetProperty("items").EnumerateArray().Select(c => c.Str("id")));
            cursor = page.GetProperty("nextCursor").GetString();
        } while (cursor is not null);
        ids.Should().HaveCount(21).And.OnlyHaveUniqueItems();
        (await people[1].Client.GetJsonAsync("/api/moderation/cases?cursor=x", HttpStatusCode.BadRequest)).Code().Should().Be("invalid-request");
    }

    [Fact]
    public async Task Emails_tell_the_author_and_the_reporters_what_was_decided_and_moderators_once_a_day_that_something_waits()
    {
        var sender = new RecordingEmailSender();
        await using var factory = new AccountsApiFactory(Settings, services =>
        {
            AccountsApiFactory.FreeMemberLimit(10)(services);
            services.AddSingleton<IEmailSender>(sender);
        });
        var people = await PeopleAsync(factory, "Ada", "Bob", "Cy");
        var (author, mod) = (people[0], people[1]);
        var app = Caxadia(factory);
        async Task<IReadOnlyList<(string To, string Subject)>> SentAsync()
        {
            sender.AppEmails.Clear();
            await factory.WithScopeAsync(async sp =>
            {
                await sp.GetRequiredService<IMediator>().Send(new RemindModeratorsCommand());
                await sp.GetRequiredService<IMediator>().Send(new SendNotificationEmailsCommand());
            });
            return sender.AppEmails.Select(e => (e.To, e.Content.Subject)).ToList();
        }

        // The author can't turn these off. A reporter can: Cy hears nothing.
        foreach (var person in new[] { author, people[4] })
            await person.Client.PutJsonAsync("/api/account/notifications",
                new { activity = false, digest = "off", usageAlerts = new { includedUsage = Array.Empty<int>(), spendLimit = Array.Empty<int>() } },
                HttpStatusCode.OK);
        await ReportAsync(app, people[2], Post(author), reason: "I know them");
        (await SentAsync()).Should().Equal((mod.Email, "A report is waiting for you"));
        await ReportAsync(app, people[3], Post(author));
        await ReportAsync(app, people[4], Post(author));
        (await SentAsync()).Should().Equal((author.Email, "Your post is hidden for now"));

        var id = await OnlyCaseAsync(mod);
        await DecideAsync(mod, id, hidden: true, "This is spam");
        const string hid = "We looked at what you reported and hid it";
        (await SentAsync()).Should().BeEquivalentTo([(author.Email, "Your post stays hidden"), (people[2].Email, hid), (people[3].Email, hid)]);
        var answer = sender.AppEmails.Single(e => e.To == people[2].Email);
        (answer.ProductName, answer.Kind, answer.Content.Items, answer.Content.Action).Should().Be(("Caxadia", NotificationKind.AppActivity, null, null));
        answer.UnsubscribeUrl.Should().NotBeNull();
        AppEmailMessage.Text(answer).Should().NotContain("This is spam").And.NotContain("Text 1").And.NotContain("Author");
        var email = sender.AppEmails.Single(e => e.To == author.Email);
        (email.ProductName, email.UnsubscribeUrl, email.OneClickUnsubscribeUrl).Should().Be(("Caxadia", null, null));
        email.Content.Action!.Url.Should().Be(AccountsApiFactory.PublicUrl + "/decisions");
        AppEmailMessage.Text(email).Should().Contain("This is spam\n\nYou can appeal within 30 days.").And.Contain("Text 1 <b>of</b> post-1")
            .And.Contain("It can't be turned off.").And.NotContain("I know them").And.NotContain("Ada");

        var decision = (await ItemsAsync(author, "/api/decisions"))[0].GetProperty("id").GetInt64();
        await author.Client.PostJsonAsync($"/api/decisions/{decision}/appeal", new { text = "It isn't" }, HttpStatusCode.NoContent);
        (await SentAsync()).Should().BeEmpty("the moderator had today's");
        factory.Time.Advance(TimeSpan.FromDays(1));
        (await SentAsync()).Should().Equal((mod.Email, "A report is waiting for you"));
        var client = mod.SignedInAt(factory.Time.GetUtcNow());
        await client.PutJsonAsync($"/api/moderation/cases/{id}", new { version = "1", hidden = false, reason = "You are right" }, HttpStatusCode.OK);
        (await SentAsync()).Should().Equal((author.Email, "Your post is visible again"));

        // Another report on it: only whoever sent that one hears that it stays.
        await ReportAsync(app, people[3], Post(author, version: "2"));
        await client.PutJsonAsync($"/api/moderation/cases/{id}", new { version = "2", hidden = false, reason = "Still fine" }, HttpStatusCode.OK);
        (await SentAsync()).Should().Equal((people[3].Email, "We looked at what you reported and left it up"));

        // A Team's Owners and Admins. A profile's email comes from the account center.
        var team = (await people[3].SignedInAt(factory.Time.GetUtcNow()).PostJsonAsync("/api/workspaces", new { name = "Acme", slug = "acme" }, HttpStatusCode.Created)).Str("id");
        await client.PutJsonAsync($"/api/moderation/profiles/{team}", new { hidden = true, reason = "Spam" }, HttpStatusCode.OK);
        (await SentAsync()).Should().Equal((people[3].Email, "Acme's profile was hidden"));
        sender.AppEmails.Single().ProductName.Should().BeNull("it is about every app, so Accounts is the sender");
        factory.Time.Advance(TimeSpan.FromDays(1));
        (await SentAsync()).Should().BeEmpty("nothing waits");
    }

    [Fact]
    public async Task A_moderator_isnt_told_about_reports_only_someone_else_can_decide()
    {
        await using var factory = Factory();
        var people = await PeopleAsync(factory, "Mod2");
        await ReportAsync(Caxadia(factory), people[0], Post(people[1]));
        (await RemindAsync(factory)).Should().Be(1, "only the other moderator is");
        (await factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().NotificationEmails
            .Join(sp.GetRequiredService<AccountsDbContext>().Accounts, e => e.AccountId, a => a.Id, (_, a) => a.Sub).ToListAsync()))
            .Should().Equal(people[2].Sub);
    }

    [Fact]
    public async Task The_only_moderator_decides_about_their_own_content_too_or_three_people_could_take_it_away_for_good()
    {
        await using var factory = Factory();
        var people = await PeopleAsync(factory, "Ada", "Bob", "Cy");
        var mod = people[1];
        var app = Ayrport(factory);
        var title = new { kind = "title", id = "t1", version = "1.0", author = new { sub = mod.Sub }, url = "https://app.ayrport.test/t/1", title = "Game" };
        foreach (var person in people[2..])
            await ReportAsync(app, person, title);
        (await RemindAsync(factory)).Should().Be(1);

        var id = await OnlyCaseAsync(mod);
        var opened = await mod.Client.GetJsonAsync("/api/moderation/cases/" + id);
        (opened.GetProperty("hidden").GetBoolean(), opened.GetProperty("own").GetBoolean(), opened.GetProperty("canDecide").GetBoolean())
            .Should().Be((true, true, true));
        await DecideAsync(mod, id, hidden: false, "Nothing is wrong with it");
        (await EventsAsync(app))[^1].GetProperty("hidden").GetBoolean().Should().BeFalse();

        // Reports on their profile can be answered too, but not with a suspension.
        await ReportAsync(app, people[2], Profile(await PersonalAsync(mod), "ayrport"));
        var profile = await OnlyCaseAsync(mod);
        (await DecideAsync(mod, profile, hidden: true, expected: HttpStatusCode.Conflict)).Code().Should().Be("operator-account");
        await DecideAsync(mod, profile, hidden: false);
    }

    [Fact]
    public async Task What_is_urgent_comes_first_and_moderators_hear_of_it_within_the_hour()
    {
        var sender = new RecordingEmailSender();
        await using var factory = new AccountsApiFactory(Settings, services =>
        {
            AccountsApiFactory.FreeMemberLimit(10)(services);
            services.AddSingleton<IEmailSender>(sender);
        });
        var people = await PeopleAsync(factory, "Ada", "Bob", "Cy");
        var (author, mod) = (people[0], people[1]);
        var app = Caxadia(factory);
        async Task<string[]> ToldAsync()
        {
            sender.AppEmails.Clear();
            await RemindAsync(factory);
            await factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new SendNotificationEmailsCommand()));
            return sender.AppEmails.Where(e => e.To == mod.Email).Select(e => e.Content.Subject).ToArray();
        }
        async Task<(string, bool)[]> WaitingAsync() =>
            (await ItemsAsync(mod, "/api/moderation/cases")).Select(c => (c.Str("summary").Split(' ')[^1], c.GetProperty("urgent").GetBoolean())).ToArray();

        await ReportAsync(app, people[2], Post(author, "spam"));
        (await ToldAsync()).Should().Equal("A report is waiting for you");
        factory.Time.Advance(TimeSpan.FromMinutes(61));
        await ReportAsync(app, people[2], Post(author, "more-spam"));
        (await ToldAsync()).Should().BeEmpty("it can wait until tomorrow");

        await ReportAsync(app, people[2], Post(author, "illegal"), category: "illegal");
        (await ToldAsync()).Should().Equal("3 reports are waiting for you, 1 urgent");
        factory.Time.Advance(TimeSpan.FromMinutes(5));
        foreach (var person in people[2..])
            await ReportAsync(app, person, Post(author, "three"));
        (await ToldAsync()).Should().BeEmpty("they heard five minutes ago");
        factory.Time.Advance(TimeSpan.FromMinutes(60));
        (await ToldAsync()).Should().Equal("4 reports are waiting for you, 2 urgent");
        (await ToldAsync()).Should().BeEmpty();
        (await WaitingAsync()).Should().Equal(("illegal", true), ("three", true), ("spam", false), ("more-spam", false));
        var first = await mod.Client.GetJsonAsync("/api/moderation/cases?limit=1");
        (await mod.Client.GetJsonAsync("/api/moderation/cases?limit=2&cursor=" + first.Str("nextCursor"))).GetProperty("items").EnumerateArray()
            .Select(c => c.GetProperty("urgent").GetBoolean()).Should().Equal(true, false);

        // A decision ends it. The same people can't make the same copy urgent again.
        var id = (await ItemsAsync(mod, "/api/moderation/cases"))[0].Str("id");
        await mod.SignedInAt(factory.Time.GetUtcNow()).PutJsonAsync($"/api/moderation/cases/{id}",
            new { version = "1", hidden = false, reason = "It isn't" }, HttpStatusCode.OK);
        await ReportAsync(app, people[3], Post(author, "illegal"), category: "illegal");
        (await WaitingAsync()).Should().Equal(("three", true), ("spam", false), ("more-spam", false), ("illegal", false));
    }

    [Fact]
    public async Task Ninety_days_after_a_case_closed_only_its_decisions_are_left()
    {
        await using var factory = Factory();
        var people = await PeopleAsync(factory, "Ada");
        var (author, mod) = (people[0], people[1]);
        await ReportAsync(Caxadia(factory), people[2], Post(author, images: [new { type = "image/png", data = Png }]));
        var id = await OnlyCaseAsync(mod);
        await DecideAsync(mod, id, hidden: true);
        Task<int> PruneAsync() => factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new PruneReportsCommand()));

        factory.Time.Advance(TimeSpan.FromDays(89));
        (await PruneAsync()).Should().Be(0);
        factory.Time.Advance(TimeSpan.FromDays(2));
        (await PruneAsync()).Should().Be(1);
        (await PruneAsync()).Should().Be(0);

        var old = await mod.SignedInAt(factory.Time.GetUtcNow()).GetJsonAsync("/api/moderation/cases/" + id);
        (old.GetProperty("text").GetString(), old.GetProperty("url").GetString(), old.GetProperty("images").GetArrayLength(),
            old.GetProperty("reports").GetArrayLength(), old.GetProperty("decisions").GetArrayLength()).Should().Be((null, null, 0, 0, 1));
    }

    [Fact]
    public async Task Deleting_an_account_or_a_team_deletes_its_reports_and_cases_and_never_reuses_an_id()
    {
        await using var factory = Factory();
        var people = await PeopleAsync(factory, "Ada", "Bob");
        var (author, mod, ada, bob) = (people[0], people[1], people[2], people[3]);
        var app = Caxadia(factory);
        var team = (await bob.CreateTeamAsync("Acme", "acme")).Str("id");
        await ReportAsync(app, ada, Post(author));
        await ReportAsync(app, author, Post(bob, "bobs"));
        await ReportAsync(app, ada, Post(bob, "bobs"));
        await mod.Client.PutJsonAsync($"/api/moderation/profiles/{team}", new { hidden = true, reason = "Spam" }, HttpStatusCode.OK);
        foreach (var waiting in await ItemsAsync(mod, "/api/moderation/cases"))
            await DecideAsync(mod, waiting.Str("id"), hidden: true);
        var last = (await EventsAsync(app))[^1].GetProperty("id").GetInt64();
        last.Should().Be(3);

        var export = await author.Client.GetJsonAsync("/api/account/export");
        export.GetProperty("reports").EnumerateArray().Select(r => (r.Str("app"), r.Str("itemId"))).Should().Equal(("caxadia", "bobs"));
        export.GetProperty("contentDecisions").EnumerateArray().Select(d => d.Str("itemId")).Should().Equal("post-1");

        await author.Client.PostJsonAsync("/api/account/delete", new { confirmation = author.Email }, HttpStatusCode.NoContent);
        await bob.Client.DeleteAsync($"/api/workspaces/{team}", HttpStatusCode.NoContent);
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            (await db.ReportCases.Select(c => c.ItemId).ToListAsync()).Should().Equal("bobs");
            (await db.Reports.CountAsync()).Should().Be(1, "Ada's is left");
            (await db.ReportDecisions.CountAsync()).Should().Be(1);
        });

        await bob.Client.PostJsonAsync("/api/account/delete", new { confirmation = bob.Email }, HttpStatusCode.NoContent);
        await ReportAsync(app, ada, Profile(await PersonalAsync(mod)));
        await ReportAsync(app, mod, Post(ada, "adas"));
        await DecideAsync(mod, (await ItemsAsync(mod, "/api/moderation/cases")).Single(c => c.Str("kind") == "post").Str("id"), hidden: true);
        (await EventsAsync(app, last)).Should().ContainSingle("an app that has read everything still hears of the next one");
    }

    [PostgresFact]
    public async Task Reports_at_the_same_moment_on_postgres_hide_an_item_once_and_ids_follow_the_commits()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(Settings, postgresConnectionString: database.ConnectionString);
        var people = await PeopleAsync(factory, "Ada", "Bob", "Cy", "Dan", "Eve");
        var (author, mod) = (people[0], people[1]);
        var app = Caxadia(factory);
        string[] items = ["a", "b", "c"];

        await Task.WhenAll(items.SelectMany(id => people[2..].Select(p =>
            ReportAsync(app, p, Post(author, id, images: [new { type = "image/png", data = Png }])))));

        var hidden = await EventsAsync(app);
        hidden.Select(e => e.Str("itemId")).Should().BeEquivalentTo(items);
        hidden.Select(e => e.GetProperty("id").GetInt64()).Should().BeInAscendingOrder();
        (await database.ScalarAsync("SELECT count(*) FROM \"Reports\"")).Should().Be(15);
        (await database.ScalarAsync("SELECT count(*) FROM \"ReportImages\"")).Should().Be(3);

        await ReportAsync(app, people[2], Post(author, "d"));
        await ReportAsync(app, people[2], Post(author, "e"));
        (await RemindAsync(factory)).Should().Be(1);
        (await RemindAsync(factory)).Should().Be(0);
        var pages = new List<JsonElement>();
        for (var cursor = ""; cursor is not null; cursor = pages[^1].GetProperty("nextCursor").GetString())
            pages.Add(await mod.Client.GetJsonAsync("/api/moderation/cases?limit=2&cursor=" + cursor));
        var waiting = pages.SelectMany(p => p.GetProperty("items").EnumerateArray()).ToArray();
        waiting.Select(c => c.GetProperty("urgent").GetBoolean()).Should().Equal(true, true, true, false, false);
        await Task.WhenAll(waiting.Select(c => DecideAsync(mod, c.Str("id"), hidden: false)));
        (await ItemsAsync(author, "/api/decisions")).Should().HaveCount(6, "nobody told the author about the other two");
        (await ItemsAsync(mod, "/api/moderation/cases?closed=true&limit=2")).Should().HaveCount(2);
        (await author.Client.GetJsonAsync("/api/account/export")).GetProperty("contentDecisions").GetArrayLength().Should().Be(6);
        var last = (await EventsAsync(app))[^1].GetProperty("id").GetInt64();

        await author.Client.PostJsonAsync("/api/account/delete", new { confirmation = author.Email }, HttpStatusCode.NoContent);
        (await database.ScalarAsync("SELECT count(*) FROM \"ReportDecisions\"")).Should().Be(0);
        await mod.Client.PutJsonAsync($"/api/moderation/profiles/{await PersonalAsync(people[2])}", new { hidden = true, reason = "Spam" }, HttpStatusCode.OK);
        (await EventsAsync(app, last)).Should().ContainSingle();
    }
}
