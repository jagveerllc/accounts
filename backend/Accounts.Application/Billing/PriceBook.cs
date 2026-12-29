using Accounts.Application.Catalog;
using Accounts.Domain.Billing;
using Microsoft.Extensions.Logging;

namespace Accounts.Application.Billing;

/// <summary>
/// The catalog's lookup keys resolved to Stripe prices (and the on-demand meter), cached for the process and
/// refreshed periodically (<see cref="PriceBookRefreshWorker"/>). A failed refresh clears prices when activation pins are in force.
/// Readiness fails outside Development while a key is missing (<c>BillingHealthCheck</c>).
/// </summary>
public sealed class PriceBook
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ProductCatalog _catalog;
    private readonly TimeProvider _time;
    private readonly ILogger<PriceBook> _logger;
    private volatile Snapshot? _snapshot;
    private readonly CatalogRuntime? _runtime;

    public PriceBook(ProductCatalog catalog, TimeProvider time, ILogger<PriceBook> logger, CatalogRuntime? runtime = null)
    {
        _runtime = runtime;
        _catalog = catalog;
        _time = time;
        _logger = logger;
    }

    private sealed record Snapshot(
        IReadOnlyDictionary<string, StripePrice> Prices, string? MeterId, IReadOnlyList<string> Missing, DateTime LoadedAt);

    internal ProductCatalog Catalog => _catalog;
    internal bool Pinned => _runtime?.Pins != null;

    /// <summary>When the prices were last loaded, or null before the first success.</summary>
    public DateTime? LoadedAt => _snapshot?.LoadedAt;

    /// <summary>Lookup keys (and the meter, as <c>meter:{event_name}</c>) Stripe doesn't have.</summary>
    public IReadOnlyList<string> Missing => _snapshot?.Missing ?? _catalog.Billing.LookupKeys;

    /// <summary>The last refresh error, or null.</summary>
    public string? LastError { get; private set; }

    public string? MeterId => _snapshot?.MeterId;

    public bool IsComplete => _snapshot is { Missing.Count: 0 };

    public StripePrice? Find(string? lookupKey) =>
        lookupKey is not null && _snapshot is { } s && s.Prices.TryGetValue(lookupKey, out var price) ? price : null;

    /// <summary>The catalog item a subscription item's price stands for: by lookup key, else by its <c>catalog_item</c> metadata.</summary>
    public BillingItem? ItemFor(StripePrice price)
    {
        var key = _catalog.Billing.FindItem(price.LookupKey);
        var tag = _catalog.Billing.FindItem(price.CatalogItem);
        if (!Owned(price) || key != null && tag != null && key != tag)
            return null;
        var item = key ?? tag;
        if (_runtime?.Pins is { } pins)
        {
            // Retired prices can lose their lookup key on Stripe. Only the exact approved ID and terms may survive.
            if (item is { Retired: true } && price.LookupKey == null)
                price = price with { LookupKey = item.Key };
            return item != null && pins.Approves(_catalog, price) ? item : null;
        }
        return item is { Custom: true } && !Matches(price, item) ? null : item;
    }

    private bool Owned(StripePrice price) =>
        _catalog.InstallationId is not { } id || price.ManagedBy == $"accounts-stripe-bootstrap/{id}";

    // Explicit price versions are immutable. Legacy hosted prices still use the live Stripe amount.
    private bool Matches(StripePrice price, BillingItem item) =>
        !price.Metered && price.Currency == _catalog.Billing.Currency &&
        price.Interval == (item.Interval == BillingInterval.Yearly ? "year" : "month") &&
        price.UnitAmountCents * 10_000 == item.UnitAmountMicros;

    /// <summary>True when <paramref name="price"/> is one of the catalog's on-demand prices.</summary>
    public bool IsOnDemand(StripePrice price)
    {
        if (!Owned(price) || _catalog.Billing.OnDemand is not { } onDemand) return false;
        if (_runtime?.Pins is { } pins)
            return price.Metered && pins.Approves(_catalog, price);
        return price.LookupKey is { } key && onDemand.PriceKeys.Values.Contains(key) ||
            onDemand.PriceKeys.Values.Any(k => Find(k)?.Id == price.Id) ||
            price.Metered && price.CatalogItem is { } item && onDemand.PriceKeys.Values.Contains(item);
    }

    /// <summary>Loads the prices once if they never loaded (first use before the refresh worker ran).</summary>
    public async Task EnsureLoadedAsync(IBillingGateway gateway, CancellationToken cancellationToken)
    {
        if (_snapshot is null)
            await RefreshAsync(gateway, cancellationToken);
    }

    /// <summary>Resolves every lookup key. Returns false when Stripe can't be reached.</summary>
    public async Task<bool> RefreshAsync(IBillingGateway gateway, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var keys = _catalog.Billing.LookupKeys;
            var fetched = await gateway.GetPricesAsync(keys, cancellationToken);
            if (_runtime?.Pins is { } pins && (fetched.Count != keys.Count ||
                fetched.Select(p => p.LookupKey).Distinct().Count() != keys.Count ||
                fetched.Any(p => p.LookupKey == null || !keys.Contains(p.LookupKey) ||
                    !pins.Approves(_catalog, p))))
                throw new InvalidOperationException("Live prices differ from the active catalog receipt.");
            var prices = fetched
                .Where(p => p.LookupKey is not null && p.Active && Owned(p))
                .Where(p => _catalog.Billing.FindItem(p.LookupKey) is not { Custom: true } item || Matches(p, item))
                .GroupBy(p => p.LookupKey!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var missing = keys.Where(k => !prices.ContainsKey(k)).ToList();

            string? meterId = null;
            if (_catalog.Billing.OnDemand is { } onDemand)
            {
                meterId = await gateway.FindMeterIdAsync(onDemand.MeterEventName, cancellationToken);
                if (meterId is null)
                    missing.Add($"meter:{onDemand.MeterEventName}");
            }

            foreach (var item in _catalog.Billing.Items.Values)
            {
                if (prices.TryGetValue(item.Key, out var price) && price.UnitAmountCents * 10_000 != item.UnitAmountMicros)
                    _logger.LogInformation(
                        "Stripe price {LookupKey} is {Amount} cents; the catalog says {CatalogAmount} USD (Stripe's price is used)",
                        item.Key, price.UnitAmountCents, item.UnitAmountMicros / 1_000_000m);
            }

            if (_runtime?.Pins is { } checkedPins && checkedPins.MeterId != meterId)
                throw new InvalidOperationException("The provider meter has changed.");
            var previous = _snapshot;
            _snapshot = new Snapshot(prices, meterId, missing, _time.GetUtcNow().UtcDateTime);
            LastError = null;
            if (missing.Count > 0 && (previous is null || !previous.Missing.SequenceEqual(missing)))
                _logger.LogWarning(
                    "Stripe has no active price for these catalog lookup keys: {Missing}. Run scripts/stripe-bootstrap or fix the catalog",
                    string.Join(", ", missing));
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (_runtime?.Pins != null) _snapshot = null;
            LastError = ex.Message;
            _logger.LogWarning(ex, "Could not load prices from Stripe");
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }
}
