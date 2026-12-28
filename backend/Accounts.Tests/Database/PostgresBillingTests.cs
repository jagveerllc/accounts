using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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

        var refused = await WhileItWaitsAsync(database, team, """UPDATE "Workspaces" SET "DeletedAt" = now() WHERE "Id" = @id""",
            () => owner.Client.PostJsonAsync(url + "/credit", new { pack = "credit_pack_10" }, HttpStatusCode.NotFound));
        refused.Code().Should().Be("workspace-not-found");
        s.Stripe.PaymentCheckouts.Should().BeEmpty();
    }

    [PostgresFact]
    public async Task A_change_that_waited_is_refused_to_whoever_lost_the_role_meanwhile()
    {
        await using var database = TemporaryDatabase.Create();
        await using var s = BillingSetup.Create(postgresConnectionString: database.ConnectionString);
        var owner = new TestUser(s.Factory, "Owner");
        var ada = new TestUser(s.Factory, "Ada");
        var team = (await owner.CreateTeamAsync("Acme")).Str("id");
        await owner.AddMemberAsync(team, ada, "viewer");
        var url = $"/api/workspaces/{team}/billing";
        const string demote = """UPDATE "WorkspaceMembers" SET "Role" = 'Member' WHERE "WorkspaceId" = @id AND "Role" = 'Owner'""";
        await using var data = NpgsqlDataSource.Create(database.ConnectionString);
        async Task RefusedAsync(string code, Func<Task<HttpResponseMessage>> change)
        {
            var refused = await WhileItWaitsAsync(database, team, demote, async () => await ApiExtensions.ReadAsync(await change(), HttpStatusCode.Forbidden));
            refused.Code().Should().Be(code);
            await using var again = data.CreateCommand("""UPDATE "WorkspaceMembers" SET "Role" = 'Owner' WHERE "Role" = 'Member'""");
            await again.ExecuteNonQueryAsync();
        }

        var plan = new { product = "chaox", tier = "team", interval = "monthly", seats = 1 };
        await RefusedAsync("owner-only", () => owner.Client.PostAsJsonAsync(url + "/checkout", plan));
        // Somebody takes a seat while it waits: one is too few now.
        var few = await WhileItWaitsAsync(database, team, """UPDATE "WorkspaceMembers" SET "Role" = 'Admin' WHERE "WorkspaceId" = @id AND "Role" = 'Viewer'""",
            () => owner.Client.PostJsonAsync(url + "/checkout", plan, HttpStatusCode.BadRequest));
        few.Code().Should().Be("seats-below-members");
        s.Stripe.SubscriptionCheckouts.Should().BeEmpty();

        var subscription = await s.SubscribeAsync(owner, team, "chaox", "team", seats: 3);
        var updates = s.Stripe.Updates.Count;
        await RefusedAsync("owner-only", () => owner.Client.PostAsync(url + "/cancel", null));
        await RefusedAsync("insufficient-role", () => owner.Client.PutAsJsonAsync(url + "/on-demand", new { enabled = true, spendLimitUsd = 100_000 }));
        await RefusedAsync("insufficient-role", () => owner.Client.PostAsJsonAsync(url + "/credit", new { pack = "credit_pack_10" }));
        s.Stripe.Updates.Should().HaveCount(updates);
        subscription.CancelAtPeriodEnd.Should().BeFalse();

        await owner.Client.PostJsonAsync(url + "/cancel", null, HttpStatusCode.OK);
        await RefusedAsync("owner-only", () => owner.Client.PostAsync(url + "/resume", null));
        subscription.CancelAtPeriodEnd.Should().BeTrue();
        await owner.Client.PostJsonAsync(url + "/resume", null, HttpStatusCode.OK);

        await owner.Client.ConfirmPlanAsync(url + "/changes", new { products = new[] { "chaox" }, interval = "monthly", seats = 2 }, HttpStatusCode.OK);
        await RefusedAsync("owner-only", () => owner.Client.DeleteAsync(url + "/changes/pending"));
        (await owner.Client.GetJsonAsync(url)).GetProperty("subscription").GetProperty("pending").GetProperty("seats").GetInt32().Should().Be(2);
    }

    /// <summary>Another change holds the team's billing lock, as one does while it talks to Stripe, and changes the team (<c>@id</c>).</summary>
    private static Task<JsonElement> WhileItWaitsAsync(TemporaryDatabase database, string team, string change, Func<Task<JsonElement>> request) =>
        database.WhileItWaitsAsync("WorkspaceBillings", team, $"""
            INSERT INTO "WorkspaceBillings" ("WorkspaceId", "Status", "Items", "CancelAtPeriodEnd", "OnDemandEnabled", "SpendLimitMicros", "Version")
            VALUES (@id, 'None', '[]', FALSE, FALSE, 0, 0) ON CONFLICT ("WorkspaceId") DO NOTHING;
            SELECT 1 FROM "WorkspaceBillings" WHERE "WorkspaceId" = @id FOR UPDATE;
            {change};
            """, request);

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
