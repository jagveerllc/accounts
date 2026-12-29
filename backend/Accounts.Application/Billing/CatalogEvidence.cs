using System.Security.Cryptography;
using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Domain.Billing;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Billing;

/// <summary>Attested, normalized read-only provider export. Customer identifiers are never journaled.</summary>
public sealed record CatalogEvidence(int Version, CommercialScope Scope, DateTimeOffset CapturedAt,
    string CatalogRevision, string? MeterId, StripePrice[] Prices, SubscriptionEvidence[] Subscriptions)
{
    public const int MaxBytes = 16 * 1024 * 1024;
    public static (CatalogEvidence Evidence, string Digest) Read(string path)
    {
        using var stream = File.OpenRead(path);
        Check(stream.Length is > 0 and <= MaxBytes);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        Check(stream.ReadByte() < 0);
        return (JsonSerializer.Deserialize<CatalogEvidence>(bytes, CatalogProposal.Json)
                ?? throw new InvalidDataException("Missing provider evidence."),
            Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static void Check(bool valid)
    {
        if (!valid) throw new InvalidOperationException("Provider export is stale, incomplete or inconsistent with billing.");
    }

    public async Task<CatalogPins> ReconcileAsync(IAccountsDbContext db, CatalogProposal proposal,
        DateTimeOffset approved, DateTimeOffset now, string digest, CancellationToken ct)
    {
        Check(Version == 1 && Scope == proposal.Scope && Scope.StripeAccount != null &&
            CatalogRevision == proposal.Catalog.Revision() && CapturedAt.Offset == TimeSpan.Zero &&
            CapturedAt >= approved && CapturedAt <= now && CapturedAt >= now.AddMinutes(-15));
        var catalog = new ProductCatalog(proposal.Catalog.Options());
        var billing = catalog.Billing;
        var expected = billing.LookupKeys.Concat(billing.Items.Keys).ToHashSet(StringComparer.Ordinal);
        Check(Prices.Length == expected.Count && Prices.All(p => p != null && p.LookupKey != null &&
            expected.Remove(p.LookupKey) && p.Id.StartsWith("price_", StringComparison.Ordinal) && p.Id.Length > 6 &&
            p.Id.Length <= 255 && p.Id.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') &&
            CatalogPins.Matches(catalog, p, MeterId, !billing.Items.TryGetValue(p.LookupKey, out var item) || !item.Retired)) &&
            Prices.Select(p => p.Id).Distinct().Count() == Prices.Length);
        Check(billing.OnDemand == null ? MeterId == null : MeterId is { Length: > 4 and <= 255 } &&
            MeterId.StartsWith("mtr_", StringComparison.Ordinal) && MeterId.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'));
        var prices = Prices.ToDictionary(p => p.LookupKey!);
        Check(Subscriptions.All(s => s != null && !string.IsNullOrWhiteSpace(s.Id)) &&
            Subscriptions.Select(s => s.Id).Distinct().Count() == Subscriptions.Length);
        var subscriptions = Subscriptions.ToDictionary(s => s.Id);
        Check(!await db.DuplicateSubscriptions.AnyAsync(s => s.CanceledAt == null || s.RefundedAt == null, ct));
        await foreach (var row in db.WorkspaceBillings.AsNoTracking().AsAsyncEnumerable().WithCancellation(ct))
        {
            // Resolve in-flight changes before taking the snapshot. Never guess which price a buyer accepted.
            Check(row.CheckoutSessionId == null && row.PendingItems == null &&
                (row.RetainedItems == null || row.RetainedUntil <= now.UtcDateTime));
            if (!row.HasLiveSubscription)
            {
                Check(!row.Status.IsLive() && (row.StripeSubscriptionId == null || row.Status != SubscriptionStatus.None));
                continue;
            }
            if (!subscriptions.Remove(row.StripeSubscriptionId!, out var provider))
                throw new InvalidOperationException("The provider export omits an occupied subscription.");
            Check(row.StripeCustomerId != null && row.StripeCustomerId == provider.CustomerId &&
                row.WorkspaceId == provider.WorkspaceId && row.Status == SubscriptionStatuses.FromStripe(provider.Status) &&
                row.CancelAtPeriodEnd == provider.CancelAtPeriodEnd && row.CurrentPeriodStart == provider.Start.UtcDateTime &&
                row.CurrentPeriodEnd == provider.End.UtcDateTime && provider.Start <= now && provider.End > now &&
                row.Items.Count > 0 && row.Items.Count == provider.Items.Length &&
                provider.Items.All(i => i != null && i.Quantity > 0) &&
                provider.Items.Select(i => i.PriceId).Distinct().Count() == provider.Items.Length &&
                row.Items.Select(i => i.Item).Distinct().Count() == row.Items.Count);
            foreach (var line in row.Items)
                Check(billing.FindItem(line.Item) is { } item && item.Interval == row.Interval &&
                    provider.Items.Any(i => i.PriceId == prices[line.Item].Id && i.Quantity == line.Quantity));
            Check(row.OnDemandItemId == provider.OnDemandItemId && (row.OnDemandItemId == null
                ? provider.MeterPriceId == null
                : billing.OnDemand != null && row.Interval is { } interval &&
                    billing.OnDemand.PriceKeys.TryGetValue(interval, out var meter) && prices[meter].Id == provider.MeterPriceId));
        }
        Check(subscriptions.Count == 0);
        return new(digest, MeterId, prices.ToDictionary(k => k.Key, k => k.Value.Id));
    }
}

public sealed record SubscriptionEvidence(string Id, string CustomerId, string WorkspaceId, string Status,
    bool CancelAtPeriodEnd, DateTimeOffset Start, DateTimeOffset End, string? OnDemandItemId,
    string? MeterPriceId, SubscriptionPrice[] Items);
public sealed record SubscriptionPrice(string PriceId, int Quantity);

/// <summary>Runtime binding used for every subsequent Stripe price refresh, including legacy products.</summary>
public sealed record CatalogPins(string EvidenceDigest, string? MeterId, Dictionary<string, string> PriceIds)
{
    public bool Approves(ProductCatalog catalog, StripePrice price) =>
        price.LookupKey is { } key && PriceIds.TryGetValue(key, out var id) && id == price.Id &&
        Matches(catalog, price, MeterId, catalog.Billing.FindItem(key)?.Retired != true);

    internal static bool Matches(ProductCatalog catalog, StripePrice price, string? meterId, bool active)
    {
        var key = price.LookupKey;
        var billing = catalog.Billing;
        var owner = catalog.InstallationId is { } id ? $"accounts-stripe-bootstrap/{id}" : "accounts-stripe-bootstrap";
        if (key == null || price.ManagedBy != owner || price.CatalogItem != key || price.Currency != billing.Currency ||
            active && !price.Active || price.UnitAmountCents is not > 0 ||
            price.IntervalCount != (price.Interval == null ? (long?)null : 1) ||
            (price.Metered ? meterId == null || price.MeterId != meterId : price.MeterId != null) ||
            price.UnitAmountDecimal != null && price.UnitAmountDecimal != price.UnitAmountCents) return false;
        bool Product(string product) => price.ProductId == StripePrice.ProductFor(product, catalog.InstallationId);
        static string Term(BillingInterval interval) => interval == BillingInterval.Monthly ? "month" : "year";
        if (billing.FindItem(key) is { } plan)
            return Product(plan.Product) && !price.Metered && price.Interval == Term(plan.Interval) && price.UnitAmountCents == plan.UnitAmountMicros / 10_000m;
        if (billing.CreditPacks.TryGetValue(key, out var pack))
            return Product("credit") && !price.Metered && price.Interval == null && price.UnitAmountCents == pack.PriceMicros / 10_000m;
        return Product("on-demand") && price.Metered && price.UnitAmountCents == 1 &&
            billing.OnDemand?.PriceKeys.Any(pair => pair.Value == key && price.Interval == Term(pair.Key)) == true;
    }
}

public sealed class CatalogRuntime
{
    public string? Revision { get; private set; }
    public CatalogPins? Pins { get; private set; }
    public void Activate(string revision, CatalogPins pins) => (Revision, Pins) = (revision, pins);
}
