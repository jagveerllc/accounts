using System.Net;
using Accounts.Application.Billing;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Npgsql;

namespace Accounts.Tests.Database;

/// <summary>Billing on a migrated PostgreSQL database (the billing row lock, JSON plan items). Needs <c>ACCOUNTS_TEST_POSTGRES</c>.</summary>
public class PostgresBillingTests
{
    [PostgresFact]
    public async Task A_credit_checkout_waiting_for_deletion_rechecks_the_team()
    {
        await using var database = TemporaryDatabase.Create();
        await using var s = BillingSetup.Create(postgresConnectionString: database.ConnectionString);
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme")).Str("id");
        await s.SubscribeAsync(owner, team, "chaox", "team");
        var url = $"/api/workspaces/{team}/billing";
        await owner.Client.PostJsonAsync(url + "/cancel", null, HttpStatusCode.OK);

        // Hold the same lock as DeleteWorkspace, leaving its soft delete uncommitted.
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using var delete = new NpgsqlCommand("""
            SELECT 1 FROM "WorkspaceBillings" WHERE "WorkspaceId" = @id FOR UPDATE;
            UPDATE "Workspaces" SET "DeletedAt" = now() WHERE "Id" = @id;
            """, connection, tx);
        delete.Parameters.AddWithValue("id", team);
        await delete.ExecuteNonQueryAsync();

        var pending = owner.Client.PostJsonAsync(url + "/credit", new { pack = "credit_pack_10" }, HttpStatusCode.NotFound);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (await database.ScalarAsync("""
            SELECT count(*) FROM pg_stat_activity
            WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%WorkspaceBillings%'
            """) == 0)
        {
            if (pending.IsCompleted)
                await pending;
            await Task.Delay(25, timeout.Token);
        }
        await tx.CommitAsync();
        (await pending).Code().Should().Be("workspace-not-found");
        s.Stripe.PaymentCheckouts.Should().BeEmpty();
    }

    [PostgresFact]
    public async Task SubscriptionChangesWebhooksAndOnDemand_OnPostgres()
    {
        await using var database = TemporaryDatabase.Create();
        await using var s = BillingSetup.Create(postgresConnectionString: database.ConnectionString);
        var owner = new TestUser(s.Factory, "Owner");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 2);

        // Concurrent deliveries of the same event and of different events for one workspace queue on the row lock.
        var (payload, signature) = FakeStripe.Event("evt_same", "customer.subscription.updated", BillingSetup.SubscriptionObject(subscription), s.Factory.Time);
        var deliveries = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => s.PostEventAsync(payload, signature))
            .Concat(Enumerable.Range(0, 4).Select(_ =>
            {
                var (other, otherSignature) = FakeStripe.Event(s.NextEventId(), "invoice.paid", BillingSetup.InvoiceObject(subscription), s.Factory.Time);
                return s.PostEventAsync(other, otherSignature);
            })));
        deliveries.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK);
        var outcomes = await Task.WhenAll(deliveries.Take(6).Select(async r => (await ApiExtensions.ReadAsync(r, HttpStatusCode.OK)).Str("outcome")));
        outcomes.Count(o => o == "applied").Should().Be(1);

        await owner.Client.ConfirmPlanAsync($"/api/workspaces/{team}/billing/changes",
            new { products = new[] { "chaox" }, interval = "monthly", seats = 3 }, HttpStatusCode.OK);
        var pending = await owner.Client.ConfirmPlanAsync($"/api/workspaces/{team}/billing/changes",
            new { products = new[] { "chaox" }, interval = "monthly", seats = 1 }, HttpStatusCode.OK);
        pending.GetProperty("subscription").GetProperty("pending").GetProperty("seats").GetInt32().Should().Be(1);

        var response = await owner.Client.PutAsync($"/api/workspaces/{team}/billing/on-demand",
            System.Net.Http.Json.JsonContent.Create(new { enabled = true, spendLimitUsd = 1 }));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var chaox = s.Factory.ClientFor(TestTokens.Service("chaox-service"));
        await chaox.UseAsync(new
        {
            workspaceId = team, product = "chaox", accountSub = owner.Sub, meter = "cloud_cpu_seconds", quantity = 640_000, idempotencyKey = "pg"
        });
        (await s.RunAsync(new ReportOnDemandUsageCommand())).Should().Be(1);
        s.Stripe.MeterEvents.Single().Value.Should().Be(100, "32 USD of usage, 30 USD included: 2 USD on-demand, billed up to the 1 USD limit");

        s.Factory.Time.SetUtcNow(subscription.PeriodEnd.AddMinutes(-10));
        (await s.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);
        subscription.Items.Single(i => !i.Price.Metered).Quantity.Should().Be(1);
    }
}
