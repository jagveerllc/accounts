using System.Collections.Concurrent;

namespace Accounts.Application.Common;

/// <summary>
/// The counters behind <c>GET /metrics</c> (docs/configuration.md, "Metrics"): worker rounds and failures, billing
/// step failures, rate-limit rejections and Stripe webhook outcomes. They count what this process did since it started,
/// as Prometheus counters do; summed across replicas they give the deployment's totals. The outbox backlogs are not
/// counted here: they are read from the database on each scrape (<see cref="GetOutboxBacklogQuery"/>).
/// </summary>
public sealed class OperationalMetrics
{
    /// <summary>A label value longer than this is cut, so a counter can't grow without bound.</summary>
    public const int MaxLabelLength = 64;

    private readonly ConcurrentDictionary<CounterKey, long> _counters = new();
    private readonly ConcurrentDictionary<string, long> _lastSuccess = new(StringComparer.Ordinal);
    private volatile bool _catalogStale;

    /// <summary>
    /// This process stands aside because a newer one stored another catalog: it writes no claims and does no billing
    /// work. Normal for the old processes of a rolling deploy, and wrong when it lasts.
    /// </summary>
    public bool CatalogStale { get => _catalogStale; set => _catalogStale = value; }

    /// <summary>A worker of this process held its lease and ran a round (successful or not).</summary>
    public void WorkerRound(string worker) => Increment(Counters.WorkerRounds, worker);

    /// <summary>A worker round threw.</summary>
    public void WorkerFailure(string worker) => Increment(Counters.WorkerFailures, worker);

    /// <summary>A worker round finished without throwing.</summary>
    public void WorkerSucceeded(string worker, DateTimeOffset at) =>
        _lastSuccess[Label(worker)] = at.ToUnixTimeSeconds();

    /// <summary>One step of the billing worker's round failed; the others still ran.</summary>
    public void BillingStepFailure(string step) => Increment(Counters.BillingStepFailures, step);

    /// <summary>A request was refused with 429 by the named rate-limit policy.</summary>
    public void RateLimitRejected(string policy) => Increment(Counters.RateLimitRejections, policy);

    /// <summary>A Stripe webhook delivery ended with this outcome (the handler's, or <c>invalid-signature</c>, …).</summary>
    public void StripeWebhook(string outcome) => Increment(Counters.StripeWebhooks, outcome);

    /// <summary>Every counter with at least one count, by metric and label value.</summary>
    public IReadOnlyList<CounterSample> CounterSamples() =>
        _counters.Select(c => new CounterSample(c.Key.Metric, c.Key.Label, c.Value))
            .OrderBy(c => c.Metric, StringComparer.Ordinal)
            .ThenBy(c => c.Label, StringComparer.Ordinal)
            .ToList();

    /// <summary>When each worker last finished a round without throwing (Unix seconds).</summary>
    public IReadOnlyList<KeyValuePair<string, long>> LastSuccesses() =>
        _lastSuccess.OrderBy(s => s.Key, StringComparer.Ordinal).ToList();

    private void Increment(string metric, string label) =>
        _counters.AddOrUpdate(new CounterKey(metric, Label(label)), 1, (_, count) => count + 1);

    private static string Label(string value) =>
        string.IsNullOrEmpty(value) ? "unknown" : value.Length > MaxLabelLength ? value[..MaxLabelLength] : value;

    private readonly record struct CounterKey(string Metric, string Label);

    /// <summary>The counters' metric names; each has one label (<see cref="CounterSample.Label"/>).</summary>
    public static class Counters
    {
        public const string WorkerRounds = "worker_rounds";
        public const string WorkerFailures = "worker_failures";
        public const string BillingStepFailures = "billing_step_failures";
        public const string RateLimitRejections = "rate_limit_rejections";
        public const string StripeWebhooks = "stripe_webhooks";
    }
}

/// <summary>One counter: its metric (<see cref="OperationalMetrics.Counters"/>), label value and count.</summary>
public sealed record CounterSample(string Metric, string Label, long Value);
