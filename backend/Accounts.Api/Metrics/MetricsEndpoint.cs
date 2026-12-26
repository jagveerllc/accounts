using System.Globalization;
using System.Text;
using Accounts.Api.Endpoints;
using Accounts.Application.ClaimSync;
using Accounts.Application.Common;
using MediatR;

namespace Accounts.Api.Metrics;

/// <summary>The <c>Metrics</c> section.</summary>
public sealed class MetricsOptions
{
    public const string SectionName = "Metrics";

    /// <summary>Serve <c>GET /metrics</c> on the API port. Default true; it is never routed publicly.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// <c>GET /metrics</c>: Prometheus text format (0.0.4) for operators. Gauges for every outbox's backlog, read from the
/// database on each scrape, and this process's counters (<see cref="OperationalMetrics"/>). Anonymous like the health
/// endpoints, cluster-internal like <c>/v1</c>: the chart's Ingress and HTTPRoute route only <c>/api</c> and the SPA, the
/// account center's nginx answers 404, and <see cref="Auth.ServiceApiPathGuard"/> refuses <c>/api/../metrics</c>. It
/// shows counts and ages only, never an ID, an email or a workspace. docs/configuration.md lists the metrics.
/// </summary>
public static class MetricsEndpoint
{
    public const string Path = "/metrics";
    public const string ContentType = "text/plain; version=0.0.4; charset=utf-8";

    public static void MapMetricsEndpoint(this WebApplication app)
    {
        app.MapGet(Path, WriteAsync).AllowAnonymous().ExcludeFromDescription();
    }

    private static async Task<IResult> WriteAsync(
        IMediator mediator, OperationalMetrics metrics, IEnumerable<IHostedService> hosted, TimeProvider time,
        ILoggerFactory loggers, CancellationToken ct)
    {
        IReadOnlyList<OutboxBacklog>? backlog = null;
        try
        {
            backlog = await mediator.Send(new GetOutboxBacklogQuery(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            loggers.CreateLogger(typeof(MetricsEndpoint)).LogWarning(ex, "Could not read the outbox backlogs for /metrics");
        }

        var workers = hosted.OfType<LeasedWorker>().Select(w => w.Name).ToList();
        return Results.Text(Render(backlog, metrics, workers, time.GetUtcNow()), ContentType);
    }

    /// <summary>The exposition text. <paramref name="backlog"/> is null when the database couldn't be read.</summary>
    public static string Render(
        IReadOnlyList<OutboxBacklog>? backlog, OperationalMetrics metrics, IReadOnlyCollection<string> workers, DateTimeOffset now)
    {
        var text = new PrometheusText();
        text.Family("accounts_build_info", "gauge", "The control plane's version (always 1).")
            .Sample("accounts_build_info", [("version", ConfigEndpoints.AppVersion)], 1);

        text.Family("accounts_outbox_backlog_up", "gauge",
                "1 when the outbox backlogs below were read from the database, 0 when it couldn't be read.")
            .Sample("accounts_outbox_backlog_up", [], backlog is null ? 0 : 1);
        if (backlog is not null)
        {
            text.Family("accounts_outbox_pending", "gauge", "Items an outbox still has to process.");
            foreach (var b in backlog)
                text.Sample("accounts_outbox_pending", [("outbox", b.Outbox)], b.Pending);

            text.Family("accounts_outbox_oldest_pending_age_seconds", "gauge",
                "How long the oldest pending item of an outbox has waited since it was due (0 when none is pending).");
            foreach (var b in backlog)
                text.Sample("accounts_outbox_oldest_pending_age_seconds", [("outbox", b.Outbox)],
                    b.OldestPendingSince is { } since ? Math.Max(0, (now - new DateTimeOffset(since, TimeSpan.Zero)).TotalSeconds) : 0);

            text.Family("accounts_outbox_retrying", "gauge", "Pending items that failed at least once and wait for a retry.");
            foreach (var b in backlog.Where(b => b.Retrying is not null))
                text.Sample("accounts_outbox_retrying", [("outbox", b.Outbox)], b.Retrying!.Value);

            text.Family("accounts_outbox_given_up", "gauge",
                "Items the worker gave up on, kept as records (abandoned meter reports, provisioning that ran out of attempts).");
            foreach (var b in backlog.Where(b => b.GivenUp is not null))
                text.Sample("accounts_outbox_given_up", [("outbox", b.Outbox)], b.GivenUp!.Value);

            text.Family("accounts_on_demand_mismatched_periods", "gauge",
                "On-demand periods reconciled in the last 31 days whose Stripe meter total differs from what the ledger reported.");
            text.Sample("accounts_on_demand_mismatched_periods", [],
                backlog.Where(b => b.Mismatched is not null).Sum(b => b.Mismatched!.Value));
        }

        text.Family("accounts_catalog_stale", "gauge",
                "1 while this process stands aside for a newer process with another catalog (no claim syncs, no billing work).")
            .Sample("accounts_catalog_stale", [], metrics.CatalogStale ? 1 : 0);

        var counters = metrics.CounterSamples();
        Counter(text, counters, OperationalMetrics.Counters.WorkerRounds, "worker", workers,
            "Rounds this process's background workers ran while holding their lease.");
        Counter(text, counters, OperationalMetrics.Counters.WorkerFailures, "worker", workers,
            "Background worker rounds that failed (an exception; the worker tries again next round).");

        text.Family("accounts_worker_last_success_timestamp_seconds", "gauge",
            "When a background worker of this process last finished a round without failing (Unix time).");
        foreach (var (worker, at) in metrics.LastSuccesses())
            text.Sample("accounts_worker_last_success_timestamp_seconds", [("worker", worker)], at);

        Counter(text, counters, OperationalMetrics.Counters.BillingStepFailures, "step", [],
            "Steps of the billing worker's rounds that failed; the other steps still ran.");
        Counter(text, counters, OperationalMetrics.Counters.RateLimitRejections, "policy", RateLimits.All,
            "Requests refused with 429 Too Many Requests, by rate-limit policy.");
        Counter(text, counters, OperationalMetrics.Counters.StripeWebhooks, "outcome", [],
            "Stripe webhook deliveries by outcome: what the handler did, duplicate, invalid-signature, too-large or failed (Stripe retries).");
        return text.ToString();
    }

    /// <summary>A counter family; <paramref name="known"/> label values are written as 0 until they count something.</summary>
    private static void Counter(
        PrometheusText text, IReadOnlyList<CounterSample> samples, string metric, string label, IReadOnlyCollection<string> known,
        string help)
    {
        var name = $"accounts_{metric}_total";
        text.Family(name, "counter", help);
        var counted = samples.Where(s => s.Metric == metric).ToDictionary(s => s.Label, s => s.Value, StringComparer.Ordinal);
        foreach (var value in known.Where(k => !counted.ContainsKey(k)))
            counted[value] = 0;
        foreach (var (value, count) in counted.OrderBy(c => c.Key, StringComparer.Ordinal))
            text.Sample(name, [(label, value)], count);
    }
}

/// <summary>Writes the Prometheus text exposition format (version 0.0.4).</summary>
public sealed class PrometheusText
{
    private readonly StringBuilder _text = new();

    public PrometheusText Family(string name, string type, string help)
    {
        _text.Append("# HELP ").Append(name).Append(' ').Append(EscapeHelp(help)).Append('\n');
        _text.Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');
        return this;
    }

    public PrometheusText Sample(string name, IReadOnlyList<(string Name, string Value)> labels, double value)
    {
        _text.Append(name);
        if (labels.Count > 0)
        {
            _text.Append('{');
            for (var i = 0; i < labels.Count; i++)
            {
                if (i > 0)
                    _text.Append(',');
                _text.Append(labels[i].Name).Append("=\"").Append(EscapeLabel(labels[i].Value)).Append('"');
            }
            _text.Append('}');
        }
        _text.Append(' ').Append(Format(value)).Append('\n');
        return this;
    }

    public override string ToString() => _text.ToString();

    private static string Format(double value) =>
        double.IsNaN(value) ? "NaN" :
        double.IsPositiveInfinity(value) ? "+Inf" :
        double.IsNegativeInfinity(value) ? "-Inf" :
        value == Math.Floor(value) && Math.Abs(value) < 1e15 ? ((long)value).ToString(CultureInfo.InvariantCulture) :
        value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string EscapeHelp(string help) => help.Replace("\\", "\\\\").Replace("\n", "\\n");

    private static string EscapeLabel(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
}
