using System.Net;
using System.Text.RegularExpressions;
using Accounts.Api.Endpoints;
using Accounts.Api.Metrics;
using Accounts.Application.Abstractions;
using Accounts.Application.ClaimSync;
using Accounts.Application.Common;
using Accounts.Domain.Accounts;
using Accounts.Domain.Billing;
using Accounts.Domain.ClaimSync;
using Accounts.Domain.Usage;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Accounts.Tests.Api;

/// <summary><c>GET /metrics</c>: Prometheus text, cluster-internal, outbox backlogs and the process's counters.</summary>
public class MetricsTests
{
    private static readonly string[] AllOutboxes =
    [
        Outboxes.ClaimSync, Outboxes.IdentityDeletion, Outboxes.IdentityProvisioning, Outboxes.MeterEventReports,
        Outboxes.OnDemandReconciliation, Outboxes.DuplicateSubscriptions, Outboxes.UsageAlerts, Outboxes.BillingCustomerUpdates,
        Outboxes.NotificationEmails
    ];

    private static async Task<string> ScrapeAsync(AccountsApiFactory factory)
    {
        var response = await factory.CreateClient().GetAsync("/metrics");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.ToString().Should().Be(MetricsEndpoint.ContentType);
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>The value of the one sample <paramref name="series"/> (name and labels, as written).</summary>
    private static double Value(string metrics, string series)
    {
        var line = metrics.Split('\n').SingleOrDefault(l => l.StartsWith(series + " ", StringComparison.Ordinal));
        line.Should().NotBeNull($"the metrics have {series}:\n{metrics}");
        return double.Parse(line![(series.Length + 1)..], System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task Metrics_AreAnonymousPrometheusText_WithEveryOutboxAndKnownCounter()
    {
        await using var factory = new AccountsApiFactory();

        var metrics = await ScrapeAsync(factory);

        Value(metrics, "accounts_outbox_backlog_up").Should().Be(1);
        Regex.IsMatch(metrics, @"^accounts_build_info\{version=""[^""]+""\} 1$", RegexOptions.Multiline).Should().BeTrue();
        foreach (var outbox in AllOutboxes)
        {
            Value(metrics, $"accounts_outbox_pending{{outbox=\"{outbox}\"}}").Should().Be(0);
            Value(metrics, $"accounts_outbox_oldest_pending_age_seconds{{outbox=\"{outbox}\"}}").Should().Be(0);
        }
        Value(metrics, "accounts_outbox_given_up{outbox=\"meter_event_reports\"}").Should().Be(0);
        Value(metrics, "accounts_outbox_given_up{outbox=\"identity_provisioning\"}").Should().Be(0);
        Value(metrics, "accounts_on_demand_mismatched_periods").Should().Be(0);
        Value(metrics, "accounts_catalog_stale").Should().Be(0);
        Value(metrics, "accounts_rate_limit_rejections_total{policy=\"anonymous\"}").Should().Be(0);
        Value(metrics, "accounts_rate_limit_rejections_total{policy=\"writes\"}").Should().Be(0);

        // Every family is declared once, with HELP and TYPE, and every sample belongs to a declared family.
        var lines = metrics.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var types = lines.Where(l => l.StartsWith("# TYPE ", StringComparison.Ordinal)).Select(l => l.Split(' ')[2]).ToList();
        types.Should().OnlyHaveUniqueItems();
        lines.Count(l => l.StartsWith("# HELP ", StringComparison.Ordinal)).Should().Be(types.Count);
        lines.Where(l => !l.StartsWith('#')).Select(l => Regex.Match(l, @"^[a-z_]+").Value).Should().OnlyContain(n => types.Contains(n));
        metrics.Should().NotContainAny("@", "sub-", "ws_");
    }

    [Fact]
    public async Task Backlogs_CountPendingItems_AndTheOldestOnesAge()
    {
        await using var factory = new AccountsApiFactory();
        // Each new account queues a claim sync; with workers off they stay pending.
        await new TestUser(factory, "Ada").Client.GetJsonAsync("/api/me");
        factory.Time.Advance(TimeSpan.FromMinutes(5));
        await new TestUser(factory, "Bob").Client.GetJsonAsync("/api/me");
        factory.Time.Advance(TimeSpan.FromMinutes(1));

        var metrics = await ScrapeAsync(factory);

        Value(metrics, "accounts_outbox_pending{outbox=\"claim_sync\"}").Should().BeGreaterThanOrEqualTo(2);
        Value(metrics, "accounts_outbox_oldest_pending_age_seconds{outbox=\"claim_sync\"}").Should().Be(360, "Ada's, six minutes ago");
        Value(metrics, "accounts_outbox_retrying{outbox=\"claim_sync\"}").Should().Be(0);
    }

    [PostgresFact]
    public async Task Backlogs_OfEveryOutbox_OnPostgres()
    {
        await using var database = TemporaryDatabase.Create();
        await using var factory = new AccountsApiFactory(postgresConnectionString: database.ConnectionString);
        var ada = new TestUser(factory, "Ada");
        var personal = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var now = factory.Time.GetUtcNow().UtcDateTime;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
            db.IdentityProvisioningRetries.Add(IdentityProvisioningRetry.First("sub-new", "HttpRequestException", now.AddMinutes(-10), now));
            db.DuplicateSubscriptions.Add(DuplicateSubscription.Detect("sub_dup", personal, now.AddMinutes(-20)));
            db.UsageAlerts.Add(UsageAlert.Create(personal, now.AddDays(-3), now.AddDays(27), UsageAlertKind.IncludedUsage, 80, 8, 10, now.AddMinutes(-30)));
            var ended = OnDemandPeriod.Create(personal, now.AddDays(-31), now.AddHours(-3));
            ended.Add(5 * OnDemandPeriod.MicrosPerCent);
            db.OnDemandPeriods.Add(ended);
            db.MeterEventReports.Add(ended.QueueReport(now.AddMinutes(-40))!);
            var account = db.Accounts.Single(a => a.Sub == ada.Sub);
            db.AccountDeletions.Add(AccountDeletion.For(account, now.AddMinutes(-50)));
            var update = BillingCustomerUpdate.For(personal, BillingCustomerField.Email, "old@example.com", account.Id, now.AddMinutes(-70));
            update.RecordFailure("StripeException", now.AddMinutes(1));
            db.BillingCustomerUpdates.Add(update);
            db.NotificationEmails.Add(NotificationEmail.AccountDeleted(account.Id, "ada@example.com", now.AddMinutes(-80)));
            await db.SaveChangesAsync();
        }

        var metrics = await ScrapeAsync(factory);

        Value(metrics, "accounts_outbox_backlog_up").Should().Be(1);
        foreach (var (outbox, age) in new[]
                 {
                     (Outboxes.IdentityProvisioning, 600), (Outboxes.DuplicateSubscriptions, 1200), (Outboxes.UsageAlerts, 1800),
                     (Outboxes.MeterEventReports, 2400), (Outboxes.IdentityDeletion, 3000),
                     // Due two hours (Billing:ReconcileDelay) after the period ended three hours ago.
                     (Outboxes.OnDemandReconciliation, 3600),
                     (Outboxes.BillingCustomerUpdates, 4200), (Outboxes.NotificationEmails, 4800)
                 })
        {
            Value(metrics, $"accounts_outbox_pending{{outbox=\"{outbox}\"}}").Should().Be(1, outbox);
            Value(metrics, $"accounts_outbox_oldest_pending_age_seconds{{outbox=\"{outbox}\"}}").Should().Be(age, outbox);
        }
        Value(metrics, "accounts_outbox_retrying{outbox=\"identity_provisioning\"}").Should().Be(1, "it failed once already");
        Value(metrics, "accounts_outbox_retrying{outbox=\"usage_alerts\"}").Should().Be(0);
        Value(metrics, "accounts_outbox_retrying{outbox=\"billing_customer_updates\"}").Should().Be(1);
        Value(metrics, "accounts_outbox_pending{outbox=\"claim_sync\"}").Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task Metrics_AreNotServed_ThroughTheApiPrefix_OrWhenTurnedOff()
    {
        await using var factory = new AccountsApiFactory();
        foreach (var target in new[] { "/api/../metrics", "/api/%2e%2e/metrics", "/api/%2E%2E/metrics" })
        {
            var context = await factory.Server.SendAsync(c =>
            {
                c.Request.Method = "GET";
                c.Request.Path = "/metrics";
                c.Features.Get<IHttpRequestFeature>()!.RawTarget = target;
            });
            context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound, target);
        }

        await using var off = new AccountsApiFactory(new Dictionary<string, string?> { ["Metrics:Enabled"] = "false" });
        (await off.CreateClient().GetAsync("/metrics")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task RateLimitRejections_AreCountedByPolicy()
    {
        await using var factory = new AccountsApiFactory();
        var client = factory.CreateClient();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 32; i++)
            statuses.Add((await client.PostAsync("/api/invitations/preview", JsonContent("{\"token\":\"nope\"}"))).StatusCode);
        statuses.Should().Contain(HttpStatusCode.TooManyRequests);

        var metrics = await ScrapeAsync(factory);

        Value(metrics, "accounts_rate_limit_rejections_total{policy=\"anonymous\"}")
            .Should().Be(statuses.Count(s => s == HttpStatusCode.TooManyRequests));
        Value(metrics, "accounts_rate_limit_rejections_total{policy=\"writes\"}").Should().Be(0);
    }

    [Fact]
    public async Task RateLimits_AreAllUsedAndCounted_AndKeepAssistantsApartFromPeople()
    {
        await using var factory = new AccountsApiFactory(new Dictionary<string, string?>
        {
            ["Connectors:Enabled"] = "true", ["App:Environment"] = "Staging", ["App:PublicUrl"] = "https://account.example.test",
            ["App:ProductLinks:chaox:AppUrl"] = "https://app.chaox.example"
        });
        var metrics = await ScrapeAsync(factory);
        var policies = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(e => (Route: e.RoutePattern.RawText!, Limit: e.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName))
            .Where(e => e.Limit is not null).ToLookup(e => e.Limit!, e => e.Route);

        policies.Select(p => p.Key).Should().BeEquivalentTo(RateLimits.All);
        foreach (var policy in RateLimits.All)
            Value(metrics, $"accounts_rate_limit_rejections_total{{policy=\"{policy}\"}}").Should().Be(0);
        policies[RateLimits.Assistants].Should().BeEquivalentTo("/api/oauth/register", "/api/oauth/token", "/api/oauth/revoke");
        policies[RateLimits.Introspection].Should().Equal("/v1/oauth/introspect");
        policies[RateLimits.Writes].Should().Contain(["/api/oauth/requests/open", "/api/oauth/requests/decide"]);
    }

    [Fact]
    public async Task StripeWebhookOutcomes_AreCounted()
    {
        await using var s = BillingSetup.Create();
        var (payload, signature) = FakeStripe.Event(s.NextEventId(), "customer.created", new { id = "cus_x", @object = "customer" }, s.Factory.Time);
        (await s.PostEventAsync(payload, signature)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await s.PostEventAsync(payload, signature)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await s.PostEventAsync(payload, "t=1,v1=00")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        // The limit is in bytes, also for a body that doesn't say its length: these are half as many characters as bytes.
        var large = new string('é', (BillingEndpoints.MaxWebhookBytes / 2) + 1);
        foreach (var chunked in new[] { false, true })
            (await s.PostEventAsync(large, signature, chunked)).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);

        var metrics = await ScrapeAsync(s.Factory);

        Value(metrics, "accounts_stripe_webhooks_total{outcome=\"ignored\"}").Should().Be(1);
        Value(metrics, "accounts_stripe_webhooks_total{outcome=\"duplicate\"}").Should().Be(1);
        Value(metrics, "accounts_stripe_webhooks_total{outcome=\"invalid-signature\"}").Should().Be(1);
        Value(metrics, "accounts_stripe_webhooks_total{outcome=\"too-large\"}").Should().Be(2);
    }

    [Fact]
    public async Task WorkerRounds_FailuresAndLastSuccess_AreCountedByLeaseName()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero));
        var metrics = new OperationalMetrics();
        var services = new ServiceCollection()
            .AddSingleton(metrics)
            .AddSingleton<TimeProvider>(time)
            .AddSingleton<IWorkerLease, InProcessWorkerLease>()
            .BuildServiceProvider();
        var worker = new ScriptedWorker(services.GetRequiredService<IServiceScopeFactory>(), fail: [false, true, false]);

        await worker.StartAsync(CancellationToken.None);
        await worker.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync(CancellationToken.None);

        var counters = metrics.CounterSamples();
        counters.Should().ContainSingle(c => c.Metric == OperationalMetrics.Counters.WorkerRounds && c.Label == "scripted")
            .Which.Value.Should().BeGreaterThanOrEqualTo(3);
        counters.Should().ContainSingle(c => c.Metric == OperationalMetrics.Counters.WorkerFailures && c.Label == "scripted")
            .Which.Value.Should().Be(1);
        metrics.LastSuccesses().Should().ContainSingle()
            .Which.Should().Be(new KeyValuePair<string, long>("scripted", time.GetUtcNow().ToUnixTimeSeconds()));

        var text = MetricsEndpoint.Render(backlog: null, metrics, ["scripted", "idle"], time.GetUtcNow());
        Value(text, "accounts_outbox_backlog_up").Should().Be(0);
        text.Should().NotContain("accounts_outbox_pending{");
        Value(text, "accounts_worker_failures_total{worker=\"scripted\"}").Should().Be(1);
        Value(text, "accounts_worker_rounds_total{worker=\"idle\"}").Should().Be(0, "known workers start at 0");
        Value(text, "accounts_worker_last_success_timestamp_seconds{worker=\"scripted\"}")
            .Should().Be(time.GetUtcNow().ToUnixTimeSeconds());
    }

    [Fact]
    public void LabelValues_AreEscaped_AndCut()
    {
        var text = new PrometheusText()
            .Family("x", "gauge", "Help with a \\ backslash\nand a line break.")
            .Sample("x", [("a", "quote \" backslash \\ newline \n end")], 1.5)
            .ToString();
        text.Should().Be(
            "# HELP x Help with a \\\\ backslash\\nand a line break.\n" +
            "# TYPE x gauge\n" +
            "x{a=\"quote \\\" backslash \\\\ newline \\n end\"} 1.5\n");

        var metrics = new OperationalMetrics();
        metrics.StripeWebhook(new string('a', 500));
        metrics.CounterSamples().Single().Label.Should().HaveLength(OperationalMetrics.MaxLabelLength);
    }

    private static StringContent JsonContent(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    /// <summary>Runs a round per entry of <paramref name="fail"/> (throwing where true), then completes <see cref="Done"/>.</summary>
    private sealed class ScriptedWorker(IServiceScopeFactory scopes, bool[] fail) : LeasedWorker(scopes, NullLogger.Instance)
    {
        private int _round;

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override string LeaseName => "scripted";

        protected override TimeSpan Interval => TimeSpan.FromMilliseconds(1);

        protected override Task WaitForNextRoundAsync(CancellationToken cancellationToken) => Task.Delay(1, cancellationToken);

        protected override Task<bool> RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken)
        {
            var round = _round++;
            if (round >= fail.Length)
            {
                Done.TrySetResult();
                return Task.FromResult(false);
            }
            if (fail[round])
                throw new InvalidOperationException("scripted failure");
            return Task.FromResult(false);
        }
    }
}
