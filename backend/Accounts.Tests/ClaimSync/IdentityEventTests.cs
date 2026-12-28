using System.Net;
using Accounts.Application.ClaimSync;
using Accounts.Infrastructure.Keycloak;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Accounts.Tests.ClaimSync;

public class IdentityEventProcessorTests
{
    private sealed class FakeEvents : IIdentityEventSource
    {
        public List<IdentityEvent> Events { get; } = [];
        public Dictionary<string, IdentityUser> Users { get; } = [];
        public List<long> Requests { get; } = [];
        public HashSet<string> Failing { get; } = [];

        public Task<IReadOnlyList<IdentityEvent>> GetEventsAsync(long fromTime, int first, int max, CancellationToken cancellationToken)
        {
            Requests.Add(fromTime);
            return Task.FromResult<IReadOnlyList<IdentityEvent>>(
                Events.Where(e => e.Time >= fromTime).OrderBy(e => e.Time).Skip(first).Take(max).ToList());
        }

        public Task<IdentityUser?> GetUserAsync(string sub, CancellationToken cancellationToken) =>
            Failing.Contains(sub)
                ? throw new HttpRequestException("Keycloak is down")
                : Task.FromResult(Users.GetValueOrDefault(sub));
    }

    private static async Task<int> ProcessAsync(AccountsApiFactory factory) =>
        await factory.WithScopeAsync(sp => sp.GetRequiredService<IdentityEventProcessor>().ProcessAsync(default));

    [Fact]
    public async Task A_registration_waiting_for_approval_creates_no_workspace_or_retry()
    {
        var events = new FakeEvents();
        await using var factory = new AccountsApiFactory(new Dictionary<string, string?>
        {
            ["Instance:Admission"] = "approval",
            ["Operator:Subjects:0"] = "sub-operator"
        }, s => s.AddSingleton<IIdentityEventSource>(events));
        events.Users["pending"] = new IdentityUser("pending", "pending@example.test", true, "Pending", "pending");
        events.Events.Add(new IdentityEvent("registration", factory.Time.GetUtcNow().ToUnixTimeMilliseconds() - 1000,
            "REGISTER", "pending"));
        (await ProcessAsync(factory)).Should().Be(0);
        (await ProcessAsync(factory)).Should().Be(0);
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            (await db.Accounts.CountAsync()).Should().Be(0);
            (await db.Workspaces.CountAsync()).Should().Be(0);
            (await db.IdentityProvisioningRetries.CountAsync()).Should().Be(0);
            (await db.OperatorDecisions.SingleAsync()).Action.Should().Be("pending");
            return true;
        });
    }

    [Fact]
    public async Task NewUsersInEvents_GetAnAccountAndPersonalWorkspace_Once()
    {
        var events = new FakeEvents();
        await using var factory = new AccountsApiFactory(configureServices: s => s.AddSingleton<IIdentityEventSource>(events));
        var now = factory.Time.GetUtcNow().ToUnixTimeMilliseconds();
        events.Users["kc-new"] = new IdentityUser("kc-new", "Nora@Example.com", true, "Nora New", "nora@example.com");
        events.Events.Add(new IdentityEvent("e1", now - 1000, "REGISTER", "kc-new"));
        events.Events.Add(new IdentityEvent("e2", now - 900, "LOGIN", "kc-new"));
        events.Events.Add(new IdentityEvent("e3", now - 800, "LOGIN", "kc-deleted"));

        (await ProcessAsync(factory)).Should().Be(1);
        (await ProcessAsync(factory)).Should().Be(0, "known users are skipped and events are read from the cursor");

        var (account, slug, queued, cursor) = await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var account = await db.Accounts.SingleAsync(a => a.Sub == "kc-new");
            var workspace = await db.Workspaces.SingleAsync(w => w.Members.Any(m => m.AccountId == account.Id));
            return (account, workspace.Slug, await db.ClaimSyncRequests.CountAsync(r => r.AccountId == account.Id),
                await db.IdentityEventCursors.SingleAsync());
        });
        account.Email.Should().Be("Nora@Example.com");
        account.EmailVerified.Should().BeTrue();
        account.Name.Should().Be("Nora New");
        slug.Should().StartWith("personal-");
        queued.Should().Be(1, "the claim sync is queued with the Personal workspace");
        cursor.LastEventTime.Should().Be(now - 800);
        events.Requests.Last().Should().Be(now - 800 - 10_000, "each read overlaps the last 10 seconds");
    }

    [Fact]
    public async Task SignIns_SetLastActive_WhichOnlyOwnersAndAdminsSee()
    {
        var events = new FakeEvents();
        await using var factory = new AccountsApiFactory(configureServices: s => s.AddSingleton<IIdentityEventSource>(events));
        var ada = new TestUser(factory, "Ada");
        var team = (await ada.CreateTeamAsync("Acme", "acme")).Str("id");
        var bob = new TestUser(factory, "Bob");
        await ada.AddMemberAsync(team, bob);
        var joined = factory.Time.GetUtcNow().UtcDateTime;

        factory.Time.Advance(TimeSpan.FromDays(3));
        var signIn = factory.Time.GetUtcNow().AddMinutes(-5);
        events.Events.Add(new IdentityEvent("e1", signIn.AddHours(-1).ToUnixTimeMilliseconds(), "LOGIN", bob.Sub));
        events.Events.Add(new IdentityEvent("e2", signIn.ToUnixTimeMilliseconds(), "LOGIN", bob.Sub));
        await ProcessAsync(factory);
        await ProcessAsync(factory); // the overlap reads both again: nothing changes

        var members = (await ada.Client.GetJsonAsync($"/api/workspaces/{team}/members")).EnumerateArray().ToList();
        var bobs = members.Single(m => m.Str("name") == "Bob");
        bobs.GetProperty("lastActiveAt").GetDateTime().Should().Be(signIn.UtcDateTime, "Bob signed in to a product");
        members.Single(m => m.Str("name") == "Ada").GetProperty("lastActiveAt").GetDateTime()
            .Should().BeOnOrAfter(joined, "Ada used the account center");

        var asMember = (await bob.Client.GetJsonAsync($"/api/workspaces/{team}/members")).EnumerateArray();
        asMember.Should().OnlyContain(m => m.GetProperty("lastActiveAt").ValueKind == System.Text.Json.JsonValueKind.Null);

        // An older event never moves it back.
        events.Events.Clear();
        events.Events.Add(new IdentityEvent("e3", signIn.AddDays(-2).ToUnixTimeMilliseconds(), "LOGIN", bob.Sub));
        factory.Time.Advance(TimeSpan.FromSeconds(1));
        await ProcessAsync(factory);
        var stored = await factory.WithScopeAsync(sp =>
            sp.GetRequiredService<AccountsDbContext>().Accounts.SingleAsync(a => a.Sub == bob.Sub));
        stored.LastSignInAt.Should().Be(signIn.UtcDateTime);
    }

    [Fact]
    public async Task FirstRead_LooksBackOneDay()
    {
        var events = new FakeEvents();
        await using var factory = new AccountsApiFactory(configureServices: s => s.AddSingleton<IIdentityEventSource>(events));

        await ProcessAsync(factory);

        events.Requests.Single().Should().Be(factory.Time.GetUtcNow().AddDays(-1).ToUnixTimeMilliseconds() - 10_000);
    }

    [Fact]
    public async Task UsersFromTheApiAreNotDuplicated_AndNeverSyncedAccountsAreQueuedAgain()
    {
        var events = new FakeEvents();
        await using var factory = new AccountsApiFactory(configureServices: s => s.AddSingleton<IIdentityEventSource>(events));
        var ada = new TestUser(factory, "Ada");
        var adaId = await ada.AccountIdAsync();
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            db.ClaimSyncRequests.RemoveRange(db.ClaimSyncRequests);
            await db.SaveChangesAsync();
        });
        events.Events.Add(new IdentityEvent("e1", factory.Time.GetUtcNow().ToUnixTimeMilliseconds(), "LOGIN", ada.Sub));

        (await ProcessAsync(factory)).Should().Be(0);

        var queued = await factory.WithScopeAsync(sp =>
            sp.GetRequiredService<AccountsDbContext>().ClaimSyncRequests.CountAsync(r => r.AccountId == adaId));
        queued.Should().Be(1, "Ada's claim was never written");
        (await factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().Accounts.CountAsync())).Should().Be(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task FullOverlapPagesCannotStarveLaterSignIns(int spacing)
    {
        var events = new FakeEvents();
        await using var factory = new AccountsApiFactory(
            new Dictionary<string, string?> { ["Keycloak:Events:PageSize"] = "2", ["Keycloak:Events:MaxPagesPerRound"] = "1" },
            s => s.AddSingleton<IIdentityEventSource>(events));
        var now = factory.Time.GetUtcNow().ToUnixTimeMilliseconds();
        for (var i = 0; i < 5; i++)
        {
            events.Users[$"kc-{i}"] = new IdentityUser($"kc-{i}", $"user{i}@example.com", true, $"User {i}", $"user{i}");
            events.Events.Add(new IdentityEvent($"e{i}", now - 100 + i * spacing, "REGISTER", $"kc-{i}"));
        }

        (await ProcessAsync(factory)).Should().Be(2);
        (await ProcessAsync(factory)).Should().Be(2);
        (await ProcessAsync(factory)).Should().Be(1);
        events.Requests.Should().HaveCount(3, "each round is still bounded");
        events.Users["late"] = new IdentityUser("late", "late@example.com", true, "Late", "late");
        events.Events.Add(new IdentityEvent("early", now - 500, "REGISTER", "late"));
        (await ProcessAsync(factory)).Should().Be(1, "after a short page we read with overlap again");
    }

    [Fact]
    public async Task FutureEventsDoNotHideNewSignInsAndAnExistingFutureCursorRecovers()
    {
        var events = new FakeEvents();
        await using var factory = new AccountsApiFactory(configureServices: s => s.AddSingleton<IIdentityEventSource>(events));
        var now = factory.Time.GetUtcNow();
        var ahead = now.AddDays(1).ToUnixTimeMilliseconds();
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            db.IdentityEventCursors.Add(Accounts.Domain.ClaimSync.IdentityEventCursor.Start(
                IdentityEventProcessor.Source, ahead, now.UtcDateTime));
            await db.SaveChangesAsync();
        });

        events.Events.Add(new IdentityEvent("future", ahead, "LOGIN", "known"));
        events.Events.Add(new IdentityEvent("real", now.ToUnixTimeMilliseconds(), "REGISTER", "known"));
        events.Users["known"] = new IdentityUser("known", null, false, "Known", "known");
        (await ProcessAsync(factory)).Should().Be(1);
        factory.Time.Advance(TimeSpan.FromSeconds(1));
        events.Events.Add(new IdentityEvent("new", factory.Time.GetUtcNow().ToUnixTimeMilliseconds(), "REGISTER", "new"));
        events.Users["new"] = new IdentityUser("new", null, false, "New", "new");
        (await ProcessAsync(factory)).Should().Be(1);
        (await factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().Accounts.SingleAsync(a => a.Sub == "known")))
            .LastSignInAt.Should().Be(now.UtcDateTime);
    }

    [PostgresFact]
    public async Task InvalidSubjectsAndTimesCannotBlockProvisioningOrCorruptTheCursor()
    {
        await using var database = TemporaryDatabase.Create();
        var events = new FakeEvents();
        await using var factory = new AccountsApiFactory(configureServices: s => s.AddSingleton<IIdentityEventSource>(events),
            postgresConnectionString: database.ConnectionString);
        var now = factory.Time.GetUtcNow().ToUnixTimeMilliseconds();
        var tooLong = new string('x', 256);
        events.Failing.Add(tooLong);
        events.Events.Add(new IdentityEvent("bad", now - 10, "REGISTER", tooLong));
        events.Events.Add(new IdentityEvent("ok", now, "REGISTER", "valid"));
        events.Events.Add(new IdentityEvent("invalid", long.MaxValue, "LOGIN", "valid"));
        events.Users["valid"] = new IdentityUser("valid", "valid@example.com", true, "Valid", "valid");
        (await ProcessAsync(factory)).Should().Be(1);
        (await factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().IdentityEventCursors.SingleAsync()))
            .LastEventTime.Should().Be(now);
    }

    [Fact]
    public async Task ManyEvents_ArePaged()
    {
        var events = new FakeEvents();
        await using var factory = new AccountsApiFactory(
            new Dictionary<string, string?> { ["Keycloak:Events:PageSize"] = "2" },
            s => s.AddSingleton<IIdentityEventSource>(events));
        var now = factory.Time.GetUtcNow().ToUnixTimeMilliseconds();
        for (var i = 0; i < 5; i++)
        {
            events.Users[$"kc-{i}"] = new IdentityUser($"kc-{i}", $"user{i}@example.com", true, $"User {i}", $"user{i}@example.com");
            events.Events.Add(new IdentityEvent($"e{i}", now - 100 + i, "REGISTER", $"kc-{i}"));
        }

        (await ProcessAsync(factory)).Should().Be(5);
        events.Requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task OneBadProfile_NeverStallsTheOthers()
    {
        var events = new FakeEvents();
        await using var factory = new AccountsApiFactory(configureServices: s => s.AddSingleton<IIdentityEventSource>(events));
        var now = factory.Time.GetUtcNow().ToUnixTimeMilliseconds();
        var longName = new string('x', 300) + " " + new string('y', 300);
        events.Users["kc-long"] = new IdentityUser("kc-long", new string('e', 300) + "@example.com", true, longName, new string('u', 400));
        events.Users["kc-flaky"] = new IdentityUser("kc-flaky", "flaky@example.com", true, "Flaky", "flaky@example.com");
        events.Users["kc-next"] = new IdentityUser("kc-next", "next@example.com", true, "Next", "next@example.com");
        events.Failing.Add("kc-flaky");
        events.Events.Add(new IdentityEvent("e1", now - 300, "REGISTER", "kc-long"));
        events.Events.Add(new IdentityEvent("e2", now - 200, "REGISTER", "kc-flaky"));
        events.Events.Add(new IdentityEvent("e3", now - 100, "REGISTER", "kc-next"));

        (await ProcessAsync(factory)).Should().Be(2, "the long profile is truncated and the failure doesn't stop the next user");

        var (accounts, retry, cursor) = await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            return (await db.Accounts.ToListAsync(), await db.IdentityProvisioningRetries.SingleAsync(),
                await db.IdentityEventCursors.SingleAsync());
        });
        accounts.Select(a => a.Sub).Should().BeEquivalentTo(["kc-long", "kc-next"]);
        accounts.Single(a => a.Sub == "kc-long").Name.Should().HaveLength(255);
        retry.Sub.Should().Be("kc-flaky");
        retry.Attempts.Should().Be(1);
        retry.LastError.Should().Be("HttpRequestException");
        cursor.LastEventTime.Should().Be(now - 100, "the cursor always moves on");

        // Not due yet: the backoff holds, even if the user signs in again.
        events.Failing.Clear();
        events.Events.Add(new IdentityEvent("e4", now - 50, "LOGIN", "kc-flaky"));
        (await ProcessAsync(factory)).Should().Be(0);

        factory.Time.Advance(TimeSpan.FromSeconds(6));
        (await ProcessAsync(factory)).Should().Be(1);
        (await factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().IdentityProvisioningRetries.CountAsync()))
            .Should().Be(0);
    }

    [Fact]
    public void RetryDelay_BacksOffToHalfAnHour()
    {
        IdentityEventProcessor.RetryDelay(1).Should().Be(TimeSpan.FromSeconds(5));
        IdentityEventProcessor.RetryDelay(3).Should().Be(TimeSpan.FromSeconds(20));
        IdentityEventProcessor.RetryDelay(20).Should().Be(TimeSpan.FromMinutes(30));
    }
}

public class KeycloakEventSourceTests
{
    private static KeycloakEventSource Create(Func<HttpRequestMessage, HttpResponseMessage> respond, out FakeHttpMessageHandler http)
    {
        http = new FakeHttpMessageHandler(respond);
        var options = Options.Create(new KeycloakOptions
        {
            BaseUrl = "http://keycloak:8080", Realm = "jagveer", ClientId = "accounts-admin", ClientSecret = "s3cret"
        });
        return new KeycloakEventSource(new KeycloakAdminClient(new HttpClient(http), options, new KeycloakTokenCache(),
            new FakeTimeProvider(DateTimeOffset.UtcNow), NullLogger<KeycloakAdminClient>.Instance));
    }

    [Fact]
    public async Task Events_AreReadOldestFirst_ForRegisterAndLogin()
    {
        var source = Create(request => request.RequestUri!.AbsolutePath.EndsWith("/events")
            ? KeycloakClaimWriterTests.Json(HttpStatusCode.OK,
                """[{"id":"b","time":20,"type":"LOGIN","userId":"u2"},{"id":"a","time":10,"type":"REGISTER","userId":"u1","details":{}}]""")
            : KeycloakClaimWriterTests.Default(request), out var http);

        var events = await source.GetEventsAsync(1234, 100, 50, default);

        events.Should().Equal(new IdentityEvent("a", 10, "REGISTER", "u1"), new IdentityEvent("b", 20, "LOGIN", "u2"));
        http.Requests[1].RequestUri!.ToString().Should().Be(
            "http://keycloak:8080/admin/realms/jagveer/events?type=REGISTER&type=LOGIN&dateFrom=1234&direction=asc&first=100&max=50");
        http.Requests[1].Headers.Authorization!.ToString().Should().Be("Bearer admin-token");
    }

    [Fact]
    public async Task Users_MapToProfiles_AndMissingUsersAreNull()
    {
        var source = Create(request => request.RequestUri!.AbsolutePath.EndsWith("/users/gone")
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.Contains("/users/")
                ? KeycloakClaimWriterTests.Json(HttpStatusCode.OK,
                    """{"id":"u1","username":"ada@example.com","email":"ada@example.com","emailVerified":true,"firstName":"Ada","lastName":"Lovelace"}""")
                : KeycloakClaimWriterTests.Default(request), out _);

        (await source.GetUserAsync("u1", default)).Should().Be(
            new IdentityUser("u1", "ada@example.com", true, "Ada Lovelace", "ada@example.com"));
        (await source.GetUserAsync("gone", default)).Should().BeNull();
    }

    [Fact]
    public async Task EventReadErrors_Throw_SoTheRoundIsRetried()
    {
        var source = Create(request => request.RequestUri!.AbsolutePath.EndsWith("/events")
            ? KeycloakClaimWriterTests.Json(HttpStatusCode.Forbidden, """{"error":"unknown_error"}""")
            : KeycloakClaimWriterTests.Default(request), out _);

        (await source.Invoking(s => s.GetEventsAsync(0, 0, 10, default)).Should().ThrowAsync<HttpRequestException>())
            .Which.Message.Should().Contain("read events").And.Contain("403");
    }
}

public class ClaimSyncSignalTests
{
    [Fact]
    public async Task Wake_EndsTheWaitEarly_AndCoalesces()
    {
        var signal = new ClaimSyncSignal();
        signal.Wake();
        signal.Wake();

        var started = DateTime.UtcNow;
        await signal.WaitAsync(TimeSpan.FromSeconds(5), default);
        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(1));

        var second = signal.WaitAsync(TimeSpan.FromMilliseconds(100), default);
        await second;
        (DateTime.UtcNow - started).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(90), "two wakes count once");
    }

    [Fact]
    public async Task AChangeInATransaction_WakesTheWorkerOnceItIsCommitted()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada");
        var (adaId, team) = (await ada.AccountIdAsync(), (await ada.CreateTeamAsync("Acme")).Str("id"));
        var signal = factory.Services.GetRequiredService<ClaimSyncSignal>();
        await signal.WaitAsync(TimeSpan.Zero, default); // what came before
        var woken = signal.WaitAsync(Timeout.InfiniteTimeSpan, default);

        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            async Task RenameAsync(string name, bool commit)
            {
                await db.InTransactionAsync(async ct =>
                {
                    db.ClearChanges();
                    var workspace = await db.Workspaces.Include(w => w.Members).SingleAsync(w => w.Id == team, ct);
                    workspace.Rename(adaId, name, factory.Time.GetUtcNow().UtcDateTime);
                    await db.SaveChangesAsync(ct);
                    await Task.Delay(50, ct);
                    woken.IsCompleted.Should().BeFalse("nobody else can see the change yet");
                    return commit ? true : throw new InvalidOperationException("rolled back");
                }, default);
            }

            await FluentActions.Awaiting(() => RenameAsync("Lost", commit: false)).Should().ThrowAsync<InvalidOperationException>();
            await RenameAsync("Kept", commit: true);
        });
        await woken.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
