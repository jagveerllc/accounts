using System.Net;
using System.Net.Http.Json;
using Accounts.Application.Abstractions;
using Accounts.Infrastructure;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Jagveer.Platform.Runtime.Database;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Accounts.Tests.Database;

/// <summary>The API on a freshly migrated PostgreSQL database. Needs <c>ACCOUNTS_TEST_POSTGRES</c>.</summary>
public class PostgresApiTests
{
    [PostgresFact]
    public async Task FullFlow_OnPostgres()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(postgresConnectionString: database.ConnectionString);
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob");

        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, bob, "admin");
        // A rename raises the claim revision in the same transaction (an explicit one, under the retrying strategy).
        await owner.Client.PatchJsonAsync($"/api/workspaces/{team}", new { name = "Acme Inc" }, HttpStatusCode.OK);
        (await database.ScalarAsync($"SELECT \"ClaimRevision\" FROM \"Workspaces\" WHERE \"Id\" = '{team}'")).Should().Be(2);
        (await bob.Client.GetJsonAsync($"/api/workspaces/{team}")).Str("role").Should().Be("admin");

        // Free teams include no usage; a credit grant (Development) funds this one.
        (await owner.Client.PostJsonAsync($"/api/workspaces/{team}/dev/credit", new { amountUsd = 1 }, HttpStatusCode.OK))
            .Str("creditUsd").Should().Be("1.000000");
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));
        var body = new { workspaceId = team, product = "chaox", accountSub = bob.Sub, meter = "chaox.cloud_cpu_seconds", quantity = 1000.5m, idempotencyKey = "pg-1" };
        var reservation = await chaox.PostJsonAsync("/v1/usage/reservations", body, HttpStatusCode.Created);
        (await chaox.PostJsonAsync($"/v1/usage/reservations/{reservation.Str("reservationId")}/commit", new { quantity = 1000.5m }, HttpStatusCode.OK))
            .Str("chargedUsd").Should().Be("0.050025");

        var usage = await owner.Client.GetJsonAsync($"/api/workspaces/{team}/usage");
        usage.Str("totalUsd").Should().Be("0.050025");
        usage.GetProperty("recent")[0].GetProperty("quantity").GetDecimal().Should().Be(1000.5m);
        usage.GetProperty("recent")[0].GetProperty("at").GetDateTime().Kind.Should().Be(DateTimeKind.Utc);

        (await factory.ProcessClaimSyncAsync()).Should().Be(2);
        (await factory.CreateClient().GetStringAsync("/health/ready")).Should().Be("Healthy");
    }

    /// <summary>
    /// Membership and security emails queue in the change's own transaction on PostgreSQL too (a deletion saves in an
    /// explicit transaction), preferences round-trip, and the data export streams from the database.
    /// </summary>
    [PostgresFact]
    public async Task NotificationsAndDataExport_OnPostgres()
    {
        await using var database = TemporaryDatabase.Create();
        var sender = new RecordingEmailSender();
        await using var factory = new AccountsApiFactory(postgresConnectionString: database.ConnectionString,
            configureServices: s => s.AddSingleton<Accounts.Application.Email.IEmailSender>(sender));
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, bob);
        await owner.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{await bob.AccountIdAsync()}", new { role = "admin" }, HttpStatusCode.OK);
        await bob.Client.PutJsonAsync("/api/account/notifications",
            new { activity = true, digest = "weekly", usageAlerts = new { includedUsage = new[] { 50, 80 }, spendLimit = new[] { 100 } } }, HttpStatusCode.OK);
        (await database.ScalarAsync(
            "SELECT count(*) FROM \"NotificationPreferences\" WHERE \"IncludedUsageAlerts\" = '50,80' AND \"SpendLimitAlerts\" = '100'"))
            .Should().Be(1);

        var export = System.Text.Json.JsonDocument.Parse(await bob.Client.GetStringAsync("/api/account/export")).RootElement;
        export.GetProperty("memberships").GetArrayLength().Should().Be(2);
        export.GetProperty("notificationPreferences").GetProperty("usageAlerts").GetProperty("spendLimit")[0].GetInt32().Should().Be(100);

        await owner.Client.DeleteAsync($"/api/workspaces/{team}/members/{await bob.AccountIdAsync()}", HttpStatusCode.NoContent);
        await bob.Client.PostJsonAsync("/api/account/delete", new { confirmation = bob.Email }, HttpStatusCode.NoContent);
        (await database.ScalarAsync("SELECT count(*) FROM \"NotificationEmails\" WHERE \"Address\" IS NOT NULL")).Should().Be(1);
        (await database.ScalarAsync("SELECT count(*) FROM \"NotificationPreferences\"")).Should().Be(0);

        (await factory.WithScopeAsync(sp => sp.GetRequiredService<MediatR.IMediator>()
            .Send(new Accounts.Application.Notifications.SendNotificationEmailsCommand()))).Should().Be(4);
        sender.Notifications.Select(n => n.Kind.ToString()).Should().Equal(
            "InvitationAccepted", "AccountDeleted");
        (await database.ScalarAsync("SELECT count(*) FROM \"NotificationEmails\" WHERE \"Address\" IS NOT NULL")).Should().Be(0);
    }

    [PostgresFact]
    public async Task ConcurrentRecords_KeepTheDailyRollupsEqualToTheRecords()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(postgresConnectionString: database.ConnectionString);
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, bob);
        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/dev/credit", new { amountUsd = 10 }, HttpStatusCode.OK);
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));

        // Forty records at once into four rollups (two members, two meters), each through a reservation.
        var responses = await Task.WhenAll(Enumerable.Range(0, 40).Select(async i =>
        {
            var body = new
            {
                workspaceId = team, product = "chaox", accountSub = i % 2 == 0 ? bob.Sub : owner.Sub,
                meter = i % 4 < 2 ? "chaox.ai_tokens" : "chaox.cloud_cpu_seconds", quantity = 10.5m + i, idempotencyKey = $"c-{i}"
            };
            var reservation = await chaox.PostJsonAsync("/v1/usage/reservations", body, HttpStatusCode.Created);
            return await chaox.PostAsync($"/v1/usage/reservations/{reservation.Str("reservationId")}/commit",
                System.Net.Http.Json.JsonContent.Create(new { quantity = body.quantity }));
        }));

        responses.Should().OnlyContain(r => r.IsSuccessStatusCode);
        (await database.ScalarAsync("SELECT count(*) FROM \"UsageDailyRollups\"")).Should().Be(4);
        (await database.ScalarAsync("SELECT sum(\"RecordCount\") FROM \"UsageDailyRollups\"")).Should().Be(40);
        (await database.ScalarAsync(
            """
            WITH expected AS (
              SELECT "WorkspaceId", "PeriodStart", ("CreatedAt" AT TIME ZONE 'UTC')::date AS "Day", "Product", "Meter", "AccountId",
                     sum("AmountMicros") AS "AmountMicros", sum("Quantity") AS "Quantity", count(*) AS "RecordCount"
              FROM "UsageRecords" GROUP BY 1, 2, 3, 4, 5, 6),
            actual AS (
              SELECT "WorkspaceId", "PeriodStart", "Day", "Product", "Meter", "AccountId", "AmountMicros"::numeric, "Quantity", "RecordCount"
              FROM "UsageDailyRollups")
            SELECT count(*) FROM ((SELECT * FROM expected EXCEPT SELECT * FROM actual) UNION ALL (SELECT * FROM actual EXCEPT SELECT * FROM expected)) differences
            """)).Should().Be(0, "every rollup is the sum of its records");

        var total = await database.ScalarAsync("SELECT sum(\"AmountMicros\") FROM \"UsageRecords\"");
        var summary = await owner.Client.GetJsonAsync($"/api/workspaces/{team}/usage");
        summary.Str("totalUsd").Should().Be((total / 1_000_000m).ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture));
        summary.GetProperty("daily").GetArrayLength().Should().Be(1);
        summary.GetProperty("byMeter").EnumerateArray().Sum(m => m.GetProperty("records").GetInt64()).Should().Be(40);
        summary.GetProperty("byMeter").EnumerateArray().Sum(m => m.GetProperty("quantity").GetDecimal())
            .Should().Be(Enumerable.Range(0, 40).Sum(i => 10.5m + i));
        (await bob.Client.GetJsonAsync($"/api/workspaces/{team}/usage")).GetProperty("byMeter").EnumerateArray()
            .Sum(m => m.GetProperty("records").GetInt64()).Should().Be(20);
        summary.GetProperty("periods").GetArrayLength().Should().Be(1);
    }

    [PostgresFact]
    public async Task TeamsCreatedAtOnce_AreCountedOneByOne()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(postgresConnectionString: database.ConnectionString);
        var ada = new TestUser(factory, "Ada");
        await ada.MeAsync();

        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => ada.Client.PostAsJsonAsync("/api/workspaces", new { name = $"Team {i}" })));

        answers.Count(a => a.StatusCode == HttpStatusCode.Created).Should().Be(3, "one person owns three Teams on Free");
        answers.Where(a => a.StatusCode != HttpStatusCode.Created).Should().OnlyContain(a => a.StatusCode == HttpStatusCode.Conflict);
    }

    [PostgresFact]
    public async Task ConcurrentRunsInAFreeTeam_NeverSpendMoreThanTheMembersOwnUsage()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(
            configureServices: AccountsApiFactory.OneDollarFree, postgresConnectionString: database.ConnectionString);
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, bob);
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));

        // 0.25 USD each, twenty at once for each member, every other one a retry of the one before: four fit into a dollar.
        var responses = await Task.WhenAll(Enumerable.Range(0, 40).Select(i =>
            chaox.PostAsync("/v1/usage/reservations", System.Net.Http.Json.JsonContent.Create(new
            {
                workspaceId = team, product = "chaox", accountSub = i < 20 ? bob.Sub : owner.Sub, meter = "cloud_cpu_seconds",
                quantity = 5_000, idempotencyKey = $"own-{i / 2}"
            }))));

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Created || r.StatusCode == HttpStatusCode.PaymentRequired);
        (await database.ScalarAsync("SELECT count(*) FROM \"UsageReservations\"")).Should().Be(8);
        (await database.ScalarAsync("SELECT count(DISTINCT \"WorkspaceId\") FROM \"UsageReservations\"")).Should().Be(2);
        (await database.ScalarAsync($"SELECT count(*) FROM \"UsageReservations\" WHERE \"WorkspaceId\" = '{team}'")).Should().Be(0);
    }

    [PostgresFact]
    public async Task ConcurrentLedgerRequests_QueueOnTheRowLock_NeverFail()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(
            configureServices: AccountsApiFactory.OneDollarFree, postgresConnectionString: database.ConnectionString);
        var owner = new TestUser(factory, "Owner");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));
        object Body(int i) => new
        {
            workspaceId = personal, product = "chaox", accountSub = owner.Sub, meter = "chaox.cloud_cpu_seconds",
            quantity = 1000, idempotencyKey = $"r-{i}"
        };

        // 1.00 USD of included usage; each reservation holds 0.05 USD, so 20 of 60 fit.
        var responses = await Task.WhenAll(Enumerable.Range(0, 60).Select(i =>
            chaox.PostAsync("/v1/usage/reservations", System.Net.Http.Json.JsonContent.Create(Body(i)))));

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Created || r.StatusCode == HttpStatusCode.PaymentRequired,
            "contention must queue, never fail");
        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(20);
        (await owner.Client.GetJsonAsync($"/api/workspaces/{personal}/usage")).GetProperty("pool").Str("reservedUsd").Should().Be("1.000000");

        // Commits and releases of the same workspace, all at once.
        var ids = new List<string>();
        foreach (var response in responses.Where(r => r.StatusCode == HttpStatusCode.Created))
            ids.Add((await ApiExtensions.ReadAsync(response, HttpStatusCode.Created)).Str("reservationId"));
        var settled = await Task.WhenAll(ids.Select((id, i) => i % 2 == 0
            ? chaox.PostAsync($"/v1/usage/reservations/{id}/commit", System.Net.Http.Json.JsonContent.Create(new { quantity = 500 }))
            : chaox.PostAsync($"/v1/usage/reservations/{id}/release", null)));
        settled.Should().OnlyContain(r => r.IsSuccessStatusCode);
        var pool = (await owner.Client.GetJsonAsync($"/api/workspaces/{personal}/usage")).GetProperty("pool");
        pool.Str("reservedUsd").Should().Be("0.000000");
        pool.Str("includedUsedUsd").Should().Be("0.250000", "10 commits of 500 seconds");
    }

    [PostgresFact]
    public async Task CommitWaitingForLedgerLock_UsesPeriodAtLockAcquisition()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(postgresConnectionString: database.ConnectionString);
        var owner = new TestUser(factory, "Owner");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));
        var hold = await chaox.PostJsonAsync("/v1/usage/reservations", new
        {
            workspaceId = personal, product = "chaox", accountSub = owner.Sub, meter = "chaox.cloud_cpu_seconds",
            quantity = 10, idempotencyKey = "waiting"
        }, HttpStatusCode.Created);

        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("SELECT 1 FROM \"WorkspaceLedgers\" FOR UPDATE", connection, transaction);
        await command.ExecuteScalarAsync();

        var commit = chaox.PostJsonAsync($"/v1/usage/reservations/{hold.Str("reservationId")}/commit", new { quantity = 10 }, HttpStatusCode.OK);
        // Advance the fake clock after the request is waiting, without a wall-clock race.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await database.ScalarAsync("""
            SELECT count(*) FROM pg_stat_activity WHERE datname = current_database()
              AND wait_event_type = 'Lock' AND query LIKE '%WorkspaceLedgers%'
            """) == 0)
        {
            commit.IsCompleted.Should().BeFalse();
            await Task.Delay(10, timeout.Token);
        }
        factory.Time.Advance(TimeSpan.FromDays(20));
        await transaction.CommitAsync();
        await commit;

        (await database.ScalarAsync("""
            SELECT count(*) FROM "WorkspaceLedgers" l
              JOIN "UsageRecords" r USING ("WorkspaceId", "PeriodStart")
              JOIN "UsageDailyRollups" d USING ("WorkspaceId", "PeriodStart")
            WHERE l."PeriodStart" = '2026-11-01T00:00:00Z' AND l."PeriodEnd" = '2026-12-01T00:00:00Z'
              AND r."CreatedAt" >= l."PeriodStart"
            """)).Should().Be(1);
    }

    [PostgresFact]
    public async Task AHeldLedgerLock_AnswersBusyWithinSeconds()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(postgresConnectionString: database.ConnectionString);
        var owner = new TestUser(factory, "Owner");
        var personal = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var chaox = factory.ClientFor(TestTokens.Service("chaox-service"));
        object Body(string key) => new
        {
            workspaceId = personal, product = "chaox", accountSub = owner.Sub, meter = "chaox.cloud_cpu_seconds",
            quantity = 10, idempotencyKey = key
        };
        await chaox.PostJsonAsync("/v1/usage/reservations", Body("first"), HttpStatusCode.Created);

        // Another session holds the workspace's ledger row.
        await using var connection = new Npgsql.NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var command = new Npgsql.NpgsqlCommand(
            "SELECT 1 FROM \"WorkspaceLedgers\" WHERE \"WorkspaceId\" = @id FOR UPDATE", connection, transaction))
        {
            command.Parameters.AddWithValue("id", personal);
            await command.ExecuteScalarAsync();
        }

        var started = System.Diagnostics.Stopwatch.StartNew();
        var response = await chaox.PostAsync("/v1/usage/reservations", System.Net.Http.Json.JsonContent.Create(Body("second")));
        started.Stop();

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(1));
        (await ApiExtensions.ReadAsync(response, HttpStatusCode.ServiceUnavailable)).Code().Should().Be("busy");
        started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8), "a lock timeout (about 2 s) is not retried");
        await transaction.RollbackAsync();
    }

    [PostgresFact]
    public async Task WorkerLease_IsHeldByOneProcessAtATime()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(postgresConnectionString: database.ConnectionString);
        factory.CreateClient();

        await using var scope = factory.Services.CreateAsyncScope();
        var lease = scope.ServiceProvider.GetRequiredService<IWorkerLease>();
        await using (var first = await lease.TryAcquireAsync("test", default))
        {
            first.Should().NotBeNull();
            (await lease.TryAcquireAsync("test", default)).Should().BeNull();
            await using var other = await lease.TryAcquireAsync("other", default);
            other.Should().NotBeNull();
        }
        await using var again = await lease.TryAcquireAsync("test", default);
        again.Should().NotBeNull();
    }

    /// <summary>A process's leases on a throwaway application name (so its connections can be found), in the server's database.</summary>
    private static (NpgsqlConnectionStringBuilder Server, IOptions<DatabaseOptions> Database) LeaseDatabase(int? maxPoolSize = null)
    {
        // Advisory locks need no schema: the server's own database will do.
        var server = new NpgsqlConnectionStringBuilder(PostgresFactAttribute.ServerConnectionString)
        {
            Database = "postgres", Timeout = 5, ApplicationName = $"lease-test-{Guid.NewGuid():N}"
        };
        var values = new Dictionary<string, string?> { ["ConnectionStrings:Database"] = server.ConnectionString };
        if (maxPoolSize is { } size)
            values["Database:MaxPoolSize"] = size.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return (server, DatabaseOf(values));
    }

    private static IOptions<DatabaseOptions> DatabaseOf(Dictionary<string, string?> settings) => new ServiceCollection()
        .AddAccountsDatabase(new ConfigurationBuilder().AddInMemoryCollection(settings).Build())
        .BuildServiceProvider().GetRequiredService<IOptions<DatabaseOptions>>();

    /// <summary>
    /// Every background worker holds its lease while it works on another connection. The leases share one connection
    /// outside the pool, so even Database:MaxPoolSize 1 keeps working.
    /// </summary>
    [PostgresFact]
    public async Task WorkerLeases_StayOffThePool_SoASmallPoolKeepsWorking()
    {
        var (server, database) = LeaseDatabase(maxPoolSize: 1);
        await using var lease = new PostgresWorkerLease(database);
        await using var other = new PostgresWorkerLease(database); // another process

        var rounds = Enumerable.Range(0, 5).Select(async i =>
        {
            var name = $"{server.ApplicationName}-{i}";
            await using var held = await lease.TryAcquireAsync(name, default);
            held.Should().NotBeNull();
            (await other.TryAcquireAsync(name, default)).Should().BeNull("another process holds it");
            await using var work = new NpgsqlConnection(database.Value.ConnectionString);
            await work.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT pg_sleep(0.2)", work);
            await command.ExecuteNonQueryAsync();
        });
        await FluentActions.Awaiting(() => Task.WhenAll(rounds)).Should().CompleteWithinAsync(TimeSpan.FromSeconds(20));

        await using var again = await lease.TryAcquireAsync($"{server.ApplicationName}-0", default);
        again.Should().NotBeNull("released");
    }

    /// <summary>
    /// Closing the lease connection while it holds locks (shutdown, an error) ends the session, so the locks are free
    /// at once. A pooled connection would go back to the pool still holding them.
    /// </summary>
    [PostgresFact]
    public async Task ClosingTheLeaseConnection_ReleasesItsLocksAtOnce()
    {
        var (server, database) = LeaseDatabase();
        var name = $"{server.ApplicationName}-held";
        var lease = new PostgresWorkerLease(database);
        (await lease.TryAcquireAsync(name, default)).Should().NotBeNull();
        await lease.DisposeAsync(); // closed while held

        // Another process: a different connection string, so a different pool.
        var otherServer = new NpgsqlConnectionStringBuilder(server.ConnectionString) { ApplicationName = server.ApplicationName + "-other" };
        await using var other = new PostgresWorkerLease(DatabaseOf(new() { ["ConnectionStrings:Database"] = otherServer.ConnectionString }));
        await using var taken = await other.TryAcquireAsync(name, default);
        taken.Should().NotBeNull();
    }

    /// <summary>The lease connection stays open between rounds; when the server drops it, the next lease opens a new one.</summary>
    [PostgresFact]
    public async Task ALeaseConnectionThatWasDropped_IsReopened()
    {
        var (server, database) = LeaseDatabase();
        await using var lease = new PostgresWorkerLease(database);
        await using (var first = await lease.TryAcquireAsync($"{server.ApplicationName}-a", default))
            first.Should().NotBeNull();

        var admin = new NpgsqlConnectionStringBuilder(server.ConnectionString) { ApplicationName = "lease-test-admin", Pooling = false };
        await using (var connection = new NpgsqlConnection(admin.ConnectionString))
        {
            await connection.OpenAsync();
            await using var terminate = new NpgsqlCommand(
                "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE application_name = @name", connection);
            terminate.Parameters.AddWithValue("name", server.ApplicationName!);
            (await terminate.ExecuteScalarAsync()).Should().Be(1L, "the lease keeps one connection open");
        }

        await using var second = await lease.TryAcquireAsync($"{server.ApplicationName}-b", default);
        second.Should().NotBeNull();
    }
}
