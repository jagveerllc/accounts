using System.Net;
using System.Text.Json;
using Accounts.Application.Accounts;
using Accounts.Application.ClaimSync;
using Accounts.Application.Common;
using Accounts.Application.Usage;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

/// <summary>
/// Self-service account deletion (saas-design.md 12.16): the preview and its blockers, the recent sign-in and the
/// typed confirmation, what happens to each workspace, the tombstone, the account-deletion feed the products read, the
/// identity provider deletion, and claims.
/// </summary>
public sealed class AccountDeletionTests
{
    private sealed class RecordingDeleter : IIdentityUserDeleter
    {
        public List<string> Deleted { get; } = [];

        public int FailuresLeft { get; set; }

        public Task<IdentityDeleteResult> DeleteAsync(string sub, CancellationToken cancellationToken)
        {
            if (FailuresLeft > 0)
            {
                FailuresLeft--;
                throw new HttpRequestException("Keycloak could not delete the user: HTTP 503");
            }
            Deleted.Add(sub);
            return Task.FromResult(IdentityDeleteResult.Deleted);
        }
    }

    private sealed class RecordingWriter : IClaimWriter
    {
        public List<string> Subs { get; } = [];

        public Task<ClaimWriteResult> WriteAsync(
            string sub, IReadOnlyDictionary<string, string> claimsByProduct, CancellationToken cancellationToken)
        {
            Subs.Add(sub);
            return Task.FromResult(ClaimWriteResult.Written);
        }
    }

    private static async Task<JsonElement> PreviewAsync(TestUser user) =>
        await user.Client.GetJsonAsync("/api/account/deletion");

    private static Task<JsonElement> DeleteAsync(HttpClient client, string confirmation, HttpStatusCode expected) =>
        client.PostJsonAsync("/api/account/delete", new { confirmation }, expected);

    private static IEnumerable<string> Names(JsonElement list) => list.EnumerateArray().Select(w => w.Str("name"));

    /// <summary>
    /// Ada has her Personal workspace, a Team of her own ("Solo"), a Team she owns with Bob ("Shared") and Bob's Team
    /// ("Bobs"), where she is a Member.
    /// </summary>
    private static async Task<(TestUser Ada, TestUser Bob)> FourWorkspacesAsync(AccountsApiFactory factory)
    {
        var ada = new TestUser(factory, "Ada");
        var bob = new TestUser(factory, "Bob");
        await ada.CreateTeamAsync("Solo", "solo");
        await ada.CreateTeamAsync("Shared", "shared");
        await ada.AddMemberAsync("shared", bob);
        await bob.CreateTeamAsync("Bobs", "bobs");
        await bob.AddMemberAsync("bobs", ada);
        return (ada, bob);
    }

    [Fact]
    public async Task Preview_lists_deleted_and_left_workspaces_and_blocks_on_a_sole_owner()
    {
        await using var factory = new AccountsApiFactory(configureServices: AccountsApiFactory.FreeMemberLimit(5));
        var (ada, bob) = await FourWorkspacesAsync(factory);

        var preview = await PreviewAsync(ada);
        preview.GetProperty("canDelete").GetBoolean().Should().BeFalse();
        preview.GetProperty("recentSignInRequired").GetBoolean().Should().BeFalse();
        preview.Str("confirmation").Should().Be("ada@example.com");
        Names(preview.GetProperty("deleted")).Should().Equal("Personal", "Solo");
        Names(preview.GetProperty("left")).Should().Equal("Bobs");
        var blocker = preview.GetProperty("blockers").EnumerateArray().Single();
        blocker.Str("code").Should().Be("sole-owner");
        blocker.Str("workspaceSlug").Should().Be("shared");

        (await DeleteAsync(ada.Client, "ada@example.com", HttpStatusCode.Conflict)).Code()
            .Should().Be("account-deletion-blocked");

        var bobId = await bob.AccountIdAsync();
        await ada.Client.PostJsonAsync("/api/workspaces/shared/transfer-ownership", new { accountId = bobId }, HttpStatusCode.OK);
        preview = await PreviewAsync(ada);
        preview.GetProperty("canDelete").GetBoolean().Should().BeTrue();
        Names(preview.GetProperty("left")).Should().Equal("Bobs", "Shared");
        preview.GetProperty("blockers").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Deleting_needs_a_recent_sign_in_and_the_typed_confirmation()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada");
        await ada.MeAsync();

        var stale = ada.SignedInAt(factory.Time.GetUtcNow() - TimeSpan.FromMinutes(16));
        (await stale.GetJsonAsync("/api/account/deletion")).GetProperty("recentSignInRequired").GetBoolean().Should().BeTrue();
        (await DeleteAsync(stale, "ada@example.com", HttpStatusCode.Forbidden)).Code().Should().Be("recent-sign-in-required");
        (await DeleteAsync(ada.SignedInAt(null), "ada@example.com", HttpStatusCode.Forbidden)).Code()
            .Should().Be("recent-sign-in-required");

        (await DeleteAsync(ada.Client, "someone@example.com", HttpStatusCode.BadRequest)).Code().Should().Be("confirmation-mismatch");
        (await DeleteAsync(ada.Client, "", HttpStatusCode.BadRequest)).Code().Should().Be("confirmation-mismatch");

        // Case and surrounding spaces don't matter; a sign-in 14 minutes ago is recent enough.
        await DeleteAsync(ada.SignedInAt(factory.Time.GetUtcNow() - TimeSpan.FromMinutes(14)), "  ADA@example.com ",
            HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Late_profile_refresh_cannot_put_personal_information_back_on_a_deleted_account()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada");
        var id = await ada.AccountIdAsync();

        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var stale = await db.Accounts.SingleAsync(a => a.Id == id);
            await DeleteAsync(ada.Client, "ada@example.com", HttpStatusCode.NoContent);
            stale.SyncProfile("late@example.com", true, "Late refresh", "late");
            stale.RecordSignIn(factory.Time.GetUtcNow().UtcDateTime);
            var save = async () => await db.SaveChangesAsync();
            await save.Should().ThrowAsync<DbUpdateConcurrencyException>();
            db.ClearChanges();
            var deleted = await db.Accounts.SingleAsync(a => a.Id == id);
            deleted.Email.Should().BeEmpty();
            deleted.Username.Should().BeNull();
            deleted.LastSignInAt.Should().BeNull();
        });
    }

    [Fact]
    public async Task Creating_a_team_cannot_leave_a_deleted_account_as_its_owner()
    {
        await using var factory = new AccountsApiFactory();
        var ada = new TestUser(factory, "Ada");
        var id = await ada.AccountIdAsync();
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var stale = await db.Accounts.SingleAsync(a => a.Id == id);
            var team = Accounts.Domain.Workspaces.Workspace.CreateTeam(stale, "Late", "late", factory.Time.GetUtcNow().UtcDateTime);
            await DeleteAsync(ada.Client, "ada@example.com", HttpStatusCode.NoContent);
            db.Workspaces.Add(team);
            var save = async () => await db.SaveChangesAsync();
            (await save.Should().ThrowAsync<Accounts.Domain.Common.DomainException>()).Which.Code.Should().Be("account-deleted");
            (await db.Workspaces.AnyAsync(w => w.Id == team.Id)).Should().BeFalse();
        });
    }

    [Fact]
    public void Deletion_allows_small_clock_skew_but_rejects_future_sign_ins()
    {
        var now = DateTimeOffset.UtcNow;
        AccountDeletionRules.NeedsRecentSignIn(now.AddSeconds(10), now).Should().BeFalse();
        AccountDeletionRules.NeedsRecentSignIn(now.AddHours(1), now).Should().BeTrue();
    }

    [Fact]
    public async Task Deleting_deletes_own_workspaces_leaves_teams_and_keeps_only_a_tombstone()
    {
        var writer = new RecordingWriter();
        var deleter = new RecordingDeleter();
        await using var factory = new AccountsApiFactory(configureServices: services =>
        {
            AccountsApiFactory.FreeMemberLimit(5)(services);
            services.AddSingleton<IClaimWriter>(writer);
            services.AddSingleton<IIdentityUserDeleter>(deleter);
        });
        var (ada, bob) = await FourWorkspacesAsync(factory);
        var adaId = await ada.AccountIdAsync();
        await ada.Client.PostJsonAsync("/api/workspaces/shared/transfer-ownership",
            new { accountId = await bob.AccountIdAsync() }, HttpStatusCode.OK);
        var personalId = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");
        await factory.ProcessClaimSyncAsync();
        writer.Subs.Clear();

        await DeleteAsync(ada.Client, "ada@example.com", HttpStatusCode.NoContent);

        // The old token no longer works: the account is gone, and it can't be provisioned again.
        (await ada.Client.GetJsonAsync("/api/me", HttpStatusCode.Forbidden)).Code().Should().Be("account-deleted");
        (await DeleteAsync(ada.Client, "ada@example.com", HttpStatusCode.Forbidden)).Code().Should().Be("account-deleted");

        // Bob's Teams go on without her.
        var bobsTeams = (await bob.MeAsync()).GetProperty("workspaces").EnumerateArray().Select(w => w.Str("name"));
        bobsTeams.Should().Equal("Personal", "Bobs", "Shared");
        foreach (var team in new[] { "bobs", "shared" })
            (await bob.Client.GetJsonAsync($"/api/workspaces/{team}/members")).EnumerateArray()
                .Select(m => m.Str("accountId")).Should().NotContain(adaId);

        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var account = await db.Accounts.SingleAsync(a => a.Id == adaId);
            account.DeletedAt.Should().NotBeNull();
            account.Email.Should().BeEmpty();
            account.EmailNormalized.Should().BeEmpty();
            account.Username.Should().BeNull();
            account.Name.Should().Be("Deleted account");
            account.Sub.Should().Be(ada.Sub);
            var own = await db.Workspaces.Where(w => w.Id == personalId || w.Slug == "solo").ToListAsync();
            own.Should().HaveCount(2).And.OnlyContain(w => w.DeletedAt != null);
            (await db.AccountDeletions.SingleAsync()).Sub.Should().Be(ada.Sub);
        });
        // The deleted Team's handle stays taken.
        (await bob.Client.PostJsonAsync("/api/workspaces", new { name = "Solo", slug = "solo" }, HttpStatusCode.Conflict))
            .Code().Should().Be("handle-taken");

        // Claims: Ada's queued syncs are dropped, never written (Bob's claim doesn't change when a member leaves).
        (await factory.ProcessClaimSyncAsync()).Should().BeGreaterThan(0);
        writer.Subs.Should().NotContain(ada.Sub);
        await factory.WithScopeAsync(async sp =>
            (await sp.GetRequiredService<AccountsDbContext>().ClaimSyncRequests.CountAsync()).Should().Be(0));

        // The identity provider's user is deleted once.
        await factory.WithScopeAsync(sp => sp.GetRequiredService<IdentityDeletionProcessor>().ProcessDueAsync(CancellationToken.None));
        await factory.WithScopeAsync(sp => sp.GetRequiredService<IdentityDeletionProcessor>().ProcessDueAsync(CancellationToken.None));
        deleter.Deleted.Should().Equal(ada.Sub);

        // A new account with the same email is a new person.
        var again = new TestUser(factory, "Ada2", email: "ada@example.com");
        (await again.MeAsync()).Str("id").Should().NotBe(adaId);
    }

    [Fact]
    public async Task Identity_provider_deletion_is_retried_with_backoff()
    {
        var deleter = new RecordingDeleter { FailuresLeft = 2 };
        await using var factory = new AccountsApiFactory(configureServices: s => s.AddSingleton<IIdentityUserDeleter>(deleter));
        var ada = new TestUser(factory, "Ada");
        await ada.MeAsync();
        await DeleteAsync(ada.Client, "ada@example.com", HttpStatusCode.NoContent);

        Task<int> RunAsync() => factory.WithScopeAsync(sp =>
            sp.GetRequiredService<IdentityDeletionProcessor>().ProcessDueAsync(CancellationToken.None));

        (await RunAsync()).Should().Be(1);
        (await RunAsync()).Should().Be(0, "the next attempt waits for its backoff");
        factory.Time.Advance(TimeSpan.FromSeconds(5));
        (await RunAsync()).Should().Be(1);
        factory.Time.Advance(TimeSpan.FromSeconds(10));
        (await RunAsync()).Should().Be(1);
        deleter.Deleted.Should().Equal(ada.Sub);
        await factory.WithScopeAsync(async sp =>
        {
            var deletion = await sp.GetRequiredService<AccountsDbContext>().AccountDeletions.SingleAsync();
            deletion.IdentityDeletedAt.Should().NotBeNull();
            deletion.IdentityAttempts.Should().Be(2);
            deletion.IdentityError.Should().BeNull();
        });
        (await RunAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Feed_lists_deleted_subjects_in_order_for_every_products_service_client()
    {
        await using var factory = new AccountsApiFactory();
        var people = new[] { new TestUser(factory, "Ada"), new TestUser(factory, "Bob"), new TestUser(factory, "Cy") };
        foreach (var person in people)
        {
            await person.MeAsync();
            await DeleteAsync(person.Client, person.Email, HttpStatusCode.NoContent);
        }

        // Each product reads it with the client it already uses for the control plane.
        var clients = new[]
        {
            TestTokens.Service("arxtic-service"),
            TestTokens.Service("caxadia-service"),
            TestTokens.Service("ayrport-service")
        };
        foreach (var token in clients)
        {
            var page = await factory.ClientFor(token).GetJsonAsync("/v1/account-deletions?after=0");
            var events = page.GetProperty("events").EnumerateArray().ToList();
            events.Select(e => e.Str("sub")).Should().Equal(people.Select(p => p.Sub));
            events.Select(e => e.GetProperty("id").GetInt64()).Should().BeInAscendingOrder();
            events.Should().OnlyContain(e => e.Str("kind") == "account_deleted");
            page.GetProperty("nextCursor").GetInt64().Should().Be(events[^1].GetProperty("id").GetInt64());
        }

        var service = factory.ClientFor(clients[0]);
        var first = await service.GetJsonAsync("/v1/account-deletions?after=0&limit=2");
        first.GetProperty("events").GetArrayLength().Should().Be(2);
        var rest = await service.GetJsonAsync($"/v1/account-deletions?after={first.GetProperty("nextCursor").GetInt64()}");
        rest.GetProperty("events").EnumerateArray().Select(e => e.Str("sub")).Should().Equal(people[2].Sub);
        var end = await service.GetJsonAsync($"/v1/account-deletions?after={rest.GetProperty("nextCursor").GetInt64()}");
        end.GetProperty("events").GetArrayLength().Should().Be(0);
        end.GetProperty("nextCursor").GetInt64().Should().Be(rest.GetProperty("nextCursor").GetInt64());
        (await service.GetJsonAsync("/v1/account-deletions?limit=101", HttpStatusCode.BadRequest)).Code().Should().Be("validation");

        // A client that isn't a product's and a user token are refused.
        (await factory.ClientFor(TestTokens.Service("other-service")).GetJsonAsync("/v1/account-deletions", HttpStatusCode.Forbidden))
            .Code().Should().Be("unknown-client");
        (await people[0].Client.GetAsync("/v1/account-deletions")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Deletion_feed_refuses_a_reader_ahead_of_the_last_committed_id_even_when_empty()
    {
        await using var factory = new AccountsApiFactory();
        var service = factory.ClientFor(TestTokens.Service("arxtic-service"));
        var ada = new TestUser(factory, "Ada");

        async Task CheckAsync(long head)
        {
            var idle = await service.GetJsonAsync($"/v1/account-deletions?after={head}");
            idle.GetProperty("events").GetArrayLength().Should().Be(0);
            idle.GetProperty("nextCursor").GetInt64().Should().Be(head);

            var conflict = await service.GetJsonAsync("/v1/account-deletions?after=100", HttpStatusCode.Conflict);
            conflict.Code().Should().Be("deletion-cursor-ahead");
            conflict.TryGetProperty("events", out _).Should().BeFalse();
            conflict.TryGetProperty("nextCursor", out _).Should().BeFalse();
            conflict.GetRawText().Should().NotContain(ada.Sub);
        }

        await CheckAsync(0);
        await ada.MeAsync();
        await DeleteAsync(ada.Client, ada.Email, HttpStatusCode.NoContent);
        // Simulate a restored source whose last retained deletion has ID 90.
        await factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().AccountDeletions
            .ExecuteUpdateAsync(update => update.SetProperty(d => d.Id, 90L)));
        await CheckAsync(90);
    }

    [Fact]
    public async Task A_live_subscription_blocks_until_it_is_cancelled_and_the_deletion_ends_serving()
    {
        await using var setup = BillingSetup.Create();
        var ada = new TestUser(setup.Factory, "Ada");
        var personal = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");
        await setup.SubscribeAsync(ada, personal, "ayrport", "pro");
        await ada.Client.PostJsonAsync($"/api/workspaces/{personal}/dev/credit", new { amountUsd = 5m }, HttpStatusCode.OK);

        var preview = await PreviewAsync(ada);
        preview.GetProperty("blockers").EnumerateArray().Single().Str("code").Should().Be("subscription-active");
        preview.GetProperty("deleted")[0].Str("creditUsd").Should().Be("5.000000");
        (await DeleteAsync(ada.Client, ada.Email, HttpStatusCode.Conflict)).Code().Should().Be("account-deletion-blocked");

        await ada.Client.PostJsonAsync($"/api/workspaces/{personal}/billing/cancel", null, HttpStatusCode.OK);
        (await PreviewAsync(ada)).GetProperty("canDelete").GetBoolean().Should().BeTrue();
        await DeleteAsync(ada.Client, ada.Email, HttpStatusCode.NoContent);

        // Ayrport hears that the deleted workspace can't serve any more, at once.
        var losses = (await setup.Factory.ClientFor(TestTokens.Service("ayrport-service"))
            .GetJsonAsync("/v1/entitlements/events?after=0")).GetProperty("events").EnumerateArray().ToList();
        losses.Select(e => e.Str("workspaceId")).Should().Contain(personal);
        (await setup.Factory.ClientFor(TestTokens.Service("ayrport-service"))
            .PostJsonAsync("/v1/entitlements/workspaces", new { product = "ayrport", accountSub = ada.Sub }, HttpStatusCode.OK))
            .GetArrayLength().Should().Be(0);
    }

    [PostgresFact]
    public async Task Deleting_a_maximum_length_subject_ends_access_and_preserves_the_feed_contract()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(postgresConnectionString: database.ConnectionString);
        var sub = new string('u', 255);
        var email = "person@example.com";
        var user = factory.ClientFor(TestTokens.User(sub, email, name: new string('a', 254) + "🙂", authTime: factory.Time.GetUtcNow()));
        var id = (await user.GetJsonAsync("/api/me")).Str("id");
        var owner = new TestUser(factory, "Owner");
        var team = (await owner.CreateTeamAsync("Private", "private-team")).Str("id");
        await owner.InviteAsync(team, email);
        var other = new TestUser(factory, "Other", email, emailVerified: false);
        (await other.Client.GetJsonAsync("/api/account/export")).GetProperty("invitationsReceived").GetArrayLength().Should().Be(0);
        (await user.GetJsonAsync("/api/account/export")).GetProperty("invitationsReceived").GetArrayLength().Should().Be(1);

        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var stale = await db.Accounts.SingleAsync(a => a.Id == id);
            await DeleteAsync(user, email, HttpStatusCode.NoContent);
            stale.SyncProfile("late@example.com", true, "Late", "late");
            var save = async () => await db.SaveChangesAsync();
            await save.Should().ThrowAsync<DbUpdateConcurrencyException>();
            db.ClearChanges();
            db.Workspaces.Add(Accounts.Domain.Workspaces.Workspace.CreateTeam(stale, "Late", "late", factory.Time.GetUtcNow().UtcDateTime));
            (await save.Should().ThrowAsync<Accounts.Domain.Common.DomainException>()).Which.Code.Should().Be("account-deleted");
        });
        var product = factory.ClientFor(TestTokens.Service("biostox-service"));
        var page = await product.GetJsonAsync("/v1/account-deletions?after=0");
        var entry = page.GetProperty("events").EnumerateArray().Single();
        entry.Str("kind").Should().Be("account_deleted");
        entry.Str("sub").Should().Be(sub);
        entry.GetProperty("deletedAt").GetDateTimeOffset().Should().Be(factory.Time.GetUtcNow());
        page.GetProperty("nextCursor").GetInt64().Should().Be(entry.GetProperty("id").GetInt64());
    }

    private static AccountsApiFactory Remembering(bool remember = true, string? postgres = null) => new(
        remember ? new Dictionary<string, string?> { ["Usage:RememberDeletedAccounts"] = "true" } : null,
        AccountsApiFactory.OneDollarFree, postgres);

    private static async Task<string> PersonalAsync(TestUser user) =>
        (await user.MeAsync()).GetProperty("workspaces")[0].Str("id");

    /// <summary>What is left of the Personal workspace's included usage: of 1.00 USD, 0.00005 USD a second.</summary>
    private static async Task<string> AvailableAsync(TestUser user) =>
        (await user.Client.GetJsonAsync($"/api/workspaces/{await PersonalAsync(user)}/usage")).GetProperty("pool").Str("availableUsd");

    private static object Seconds(string workspaceId, TestUser user, decimal seconds, string key) => new
    {
        workspaceId, product = "chaox", accountSub = user.Sub, meter = "cloud_cpu_seconds", quantity = seconds, idempotencyKey = key
    };

    [Fact]
    public async Task Signing_up_again_in_the_same_month_gets_only_what_is_left_of_its_included_usage()
    {
        await using var factory = Remembering();
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));
        var ada = new TestUser(factory, "Ada");
        await chaox.UseAsync(Seconds(await PersonalAsync(ada), ada, 8_000, "a"));
        // Still running when the account goes: it counts with its estimate.
        await chaox.PostJsonAsync("/v1/usage/reservations", Seconds(await PersonalAsync(ada), ada, 2_000, "b"), HttpStatusCode.Created);
        await DeleteAsync(ada.Client, "ada@example.com", HttpStatusCode.NoContent);
        await factory.WithScopeAsync(async sp =>
        {
            var kept = await sp.GetRequiredService<AccountsDbContext>().DeletedAccountUsages.SingleAsync();
            var current = sp.GetRequiredService<PrivacyHashes>().Usage("ada@example.com")[0];
            kept.AddressHash.Should().Be(current).And.MatchRegex("^v1-[A-Za-z0-9_-]{43}$");
            kept.UsedMicros.Should().Be(500_000);
            kept.ExpiresAt.Should().Be(new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        });

        var other = new TestUser(factory, "Bob");
        (await AvailableAsync(other)).Should().Be("1.000000", "only the same address counts");
        var again = new TestUser(factory, "Ada2", email: "ADA@example.com");
        (await AvailableAsync(again)).Should().Be("0.500000");
        await chaox.UseAsync(Seconds(await PersonalAsync(again), again, 4_000, "c"));
        await DeleteAsync(again.Client, "ada@example.com", HttpStatusCode.NoContent);

        // An account that used nothing doesn't make it forget.
        var third = new TestUser(factory, "Ada3", email: "ada@example.com");
        (await AvailableAsync(third)).Should().Be("0.300000");
        await DeleteAsync(third.Client, "ada@example.com", HttpStatusCode.NoContent);
        var fourth = new TestUser(factory, "Ada4", email: "ada@example.com");
        (await chaox.PostJsonAsync("/v1/usage/reservations", Seconds(await PersonalAsync(fourth), fourth, 6_001, "d"),
            HttpStatusCode.PaymentRequired)).Code().Should().Be("usage-limit");
        await chaox.UseAsync(Seconds(await PersonalAsync(fourth), fourth, 6_000, "e"));
        (await AvailableAsync(fourth)).Should().Be("0.000000");

        // Its next month is like everyone's.
        factory.Time.SetUtcNow(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        var november = new TestUser(factory, "Ada4", email: "ada@example.com");
        (await AvailableAsync(november)).Should().Be("1.000000");
    }

    [Fact]
    public async Task What_a_deleted_account_used_is_forgotten_when_the_month_ends()
    {
        await using var factory = Remembering();
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));
        var (ada, idle) = (new TestUser(factory, "Ada"), new TestUser(factory, "Idle"));
        await chaox.UseAsync(Seconds(await PersonalAsync(ada), ada, 10_000, "a"));
        await PersonalAsync(idle);
        await DeleteAsync(ada.Client, "ada@example.com", HttpStatusCode.NoContent);
        await DeleteAsync(idle.Client, "idle@example.com", HttpStatusCode.NoContent);

        Task<int> PruneAsync() => factory.WithScopeAsync(sp =>
            sp.GetRequiredService<IMediator>().Send(new PruneDeletedAccountUsagesCommand()));
        factory.Time.SetUtcNow(new DateTimeOffset(2026, 10, 31, 23, 59, 59, TimeSpan.Zero));
        (await PruneAsync()).Should().Be(0);
        factory.Time.Advance(TimeSpan.FromSeconds(1));
        var again = new TestUser(factory, "Ada2", email: "ada@example.com");
        (await AvailableAsync(again)).Should().Be("1.000000", "it no longer counts, deleted or not");
        (await PruneAsync()).Should().Be(1, "nothing was kept about an account that used nothing");
    }

    [Fact]
    public async Task Nothing_is_kept_about_a_deleted_accounts_usage_by_default()
    {
        await using var factory = Remembering(false);
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));
        var ada = new TestUser(factory, "Ada");
        await chaox.UseAsync(Seconds(await PersonalAsync(ada), ada, 10_000, "a"));
        await DeleteAsync(ada.Client, "ada@example.com", HttpStatusCode.NoContent);
        (await factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().DeletedAccountUsages.CountAsync())).Should().Be(0);
        (await AvailableAsync(new TestUser(factory, "Ada2", email: "ada@example.com"))).Should().Be("1.000000");
    }

    [PostgresFact]
    public async Task Signing_up_again_on_postgres_spends_what_is_left()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = Remembering(postgres: database.ConnectionString);
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));
        var ada = new TestUser(factory, "Ada");
        await chaox.UseAsync(Seconds(await PersonalAsync(ada), ada, 16_000, "a"));
        await DeleteAsync(ada.Client, "ada@example.com", HttpStatusCode.NoContent);

        var again = new TestUser(factory, "Ada2", email: "ada@example.com");
        await chaox.UseAsync(Seconds(await PersonalAsync(again), again, 2_000, "b"));
        (await AvailableAsync(again)).Should().Be("0.100000");
    }

    [PostgresFact]
    public async Task Concurrent_deletions_on_postgres_get_feed_ids_in_commit_order()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(postgresConnectionString: database.ConnectionString);
        var people = Enumerable.Range(0, 6).Select(i => new TestUser(factory, $"Person{i}")).ToList();
        foreach (var person in people)
            await person.MeAsync();

        await Task.WhenAll(people.Select(p => DeleteAsync(p.Client, p.Email, HttpStatusCode.NoContent)));

        var service = factory.ClientFor(TestTokens.Service("chaox-service"));
        var page = await service.GetJsonAsync("/v1/account-deletions?after=0");
        page.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("id").GetInt64())
            .Should().Equal(1, 2, 3, 4, 5, 6);
        page.GetProperty("events").EnumerateArray().Select(e => e.Str("sub")).Should().BeEquivalentTo(people.Select(p => p.Sub));
        (await service.GetJsonAsync("/v1/account-deletions?after=6")).GetProperty("nextCursor").GetInt64().Should().Be(6);
        (await service.GetJsonAsync("/v1/account-deletions?after=7", HttpStatusCode.Conflict)).Code()
            .Should().Be("deletion-cursor-ahead");
    }
}
