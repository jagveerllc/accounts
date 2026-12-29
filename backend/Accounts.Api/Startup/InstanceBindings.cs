using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Billing;
using Accounts.Application.Commerce;
using Accounts.Infrastructure.Commerce;
using Accounts.Domain.Usage;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Application.Usage;
using Accounts.Application.WorkspaceService;
using Accounts.Domain.ClaimSync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Api.Startup;

/// <summary>
/// Keep v1's stored product key as the instance ID for existing rows. Bind each ID to a single
/// software type, and each sold lookup key to a fixed set of instance profiles. A new price can
/// supersede an offer, but editing a deployed price must never expand an existing purchase.
/// </summary>
public sealed class InstanceBindings(IServiceScopeFactory scopes, ProductCatalog catalog, TimeProvider time,
    IOptions<AppOptions> app, IOptions<BillingOptions> billing, IOptions<MarketplaceOptions> marketplace) : IHostedService
{
    private const string Prefix = "instance-binding:";

    public async Task StartAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAccountsDbContext>();
        // Legacy catalogs can still have orders. Removing their product or turning the market
        // off must not lose a pending payment or a buyer's existing right to access.
        if (!marketplace.Value.Enabled) await CheckPurchasesAsync(db, [], true, ct);
        else if (db is DbContext context && context.Database.IsNpgsql())
        {
            if (!marketplace.Value.CreatorMarketplace && await context.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT FROM market_support_cases WHERE due_at IS NOT NULL) AS "Value"
                """).SingleAsync(ct))
                throw new InvalidOperationException(
                    "Keep creator support enabled until open order cases are resolved. Pause new sales with AcceptOrders.");
            await MarketStore.CheckLegacyResourcesAsync(context, marketplace.Value, ct);
        }
        if (!billing.Value.Enabled && await db.DuplicateSubscriptions.AnyAsync(
                d => d.RefundedAt == null || d.CanceledAt == null, ct))
            throw new InvalidOperationException(
                "Keep billing enabled until unwanted subscriptions have confirmed refunds and cancellations.");
        if (!billing.Value.Enabled &&
            (await db.MeterEventReports.AnyAsync(r => r.ReportedAt == null && r.AbandonedAt == null, ct) ||
             await db.OnDemandPeriods.AnyAsync(p => p.ReconciledAt == null && p.QueuedCents > 0, ct)))
            throw new InvalidOperationException("Keep billing enabled until outstanding metered usage is reconciled.");
        if (!catalog.HasInstanceBindings)
        {
            if (await db.SystemStates.AnyAsync(s => s.Key == Prefix + "installation", ct))
                throw new InvalidOperationException("This database already contains instance bindings. Restore the instance catalog.");
            if (!billing.Value.Enabled) await CheckObligationsAsync(db, ct);
            return;
        }
        CheckOrigins();
        await CheckObligationsAsync(db, ct);
        var desired = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Prefix + "installation"] = catalog.InstallationId ?? "legacy"
        };
        foreach (var instance in catalog.Products.Values)
        {
            desired[Prefix + "app:" + instance.Key] = instance.ProductId;
            if (instance.CommerceState == "retired")
                desired[Prefix + "retired:" + instance.Key] = instance.ProductId;
        }
        foreach (var price in catalog.Billing.Items.Values)
        {
            var coverage = catalog.ProfilesOf(price).OrderBy(p => p.Key, StringComparer.Ordinal);
            var contract = new
            {
                coverage, price.Version, price.Interval, price.WorkspaceKind, price.PerSeat,
                price.IncludedUsageMicros, price.CompatibleWith, price.LimitIncreases
            };
            desired[Prefix + "price:" + Digest(price.Key)] = Digest(JsonSerializer.Serialize(contract));
        }
        await db.RetryOnConflictAsync(async _ =>
        {
            var bound = await db.SystemStates.AsNoTracking().Where(s => s.Key.StartsWith(Prefix)).ToListAsync(ct);
            foreach (var binding in bound)
            {
                if (!desired.TryGetValue(binding.Key, out var value) || binding.Value != value)
                    throw new InvalidOperationException(
                        $"Binding {binding.Key} was removed or changed. Keep retired IDs and historic prices. Use a new ID for new coverage.");
            }
            foreach (var key in desired.Keys.Except(bound.Select(b => b.Key)))
                db.SystemStates.Add(SystemState.Create(key, desired[key], time.GetUtcNow().UtcDateTime));
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);
    }

    // Retirement is irreversible. Keep charging, delivery, dispute and settlement paths available
    // until each affected line is reconciled. Emergency suspension remains a reversible operation.
    private async Task CheckObligationsAsync(IAccountsDbContext db, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var retiring = catalog.Products.Values.Where(p => p.CommerceState == "retired").Select(p => p.Key).ToArray();
        if (retiring.Length > 0 &&
            (await db.Reservations.AnyAsync(r => retiring.Contains(r.Product) &&
                r.Status == ReservationStatus.Active && r.ExpiresAt > now, ct) ||
             await db.OperatorDecisions.AnyAsync(d => retiring.Contains(d.Scope) && d.Action == "grant" &&
                d.ReplacedAt == null && (d.ExpiresAt == null || d.ExpiresAt > now), ct)))
            throw new InvalidOperationException("Resolve active grants and usage reservations before retiring an instance.");

        if (retiring.Length > 0 || !billing.Value.Enabled)
        {
            bool Affected(string item) => !billing.Value.Enabled || catalog.Billing.FindItem(item) is not { } price ||
                catalog.ProductsOf(price).Any(retiring.Contains) ||
                price.LimitIncreases.Keys.Any(k => retiring.Contains(k.Split('.')[0]));
            var rows = db.WorkspaceBillings.AsNoTracking().Where(b =>
                b.StripeSubscriptionId != null || b.CheckoutSessionId != null);
            await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(ct))
            {
                if (row.HasLiveSubscription && row.Items.Any(line => Affected(line.Item)) ||
                    row.PendingItems?.Any(line => Affected(line.Item)) == true ||
                    row.RetainedUntil > now && row.RetainedItems?.Any(line => Affected(line.Item)) == true ||
                    // A payment can succeed just before local expiry. Only reconciliation clears the ID.
                    row.CheckoutSessionId != null &&
                        (row.CheckoutKey is not { } key || key.LastIndexOf('x') is not (> 0 and var end) || Affected(key[..end])))
                    throw new InvalidOperationException(
                        "Keep billing enabled and affected instances active, closed or suspended until subscriptions and checkouts are reconciled.");
            }
        }

        if (retiring.Length > 0 && marketplace.Value.Enabled)
            await CheckPurchasesAsync(db, retiring, false, ct);
    }

    private static async Task CheckPurchasesAsync(IAccountsDbContext db, string[] affected, bool all, CancellationToken ct)
    {
        if (db is DbContext context && context.Database.IsNpgsql())
        {
            var outstanding = await MarketStore.HasOutstandingPurchasesAsync(context, affected, all, ct);
            if (outstanding)
                throw new InvalidOperationException(
                    "Keep marketplace delivery and settlement enabled until outstanding purchases and provider events are reconciled.");
        }
    }

    private void CheckOrigins()
    {
        var origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { app.Value.PublicUrl.TrimEnd('/') };
        foreach (var instance in catalog.Products.Values)
        {
            if (AppOptions.Link(app.Value.ProductLinks.GetValueOrDefault(instance.Key)?.AppUrl) is not { } link)
                continue;
            var origin = new Uri(link).GetLeftPart(UriPartial.Authority);
            if (origin != link.TrimEnd('/') || !origins.Add(origin) ||
                (!origin.StartsWith("https://", StringComparison.Ordinal) && !AppOptions.IsLocalUrl(origin)))
                throw new InvalidOperationException("Instances require distinct canonical HTTPS origins or local development origins.");
        }
    }

    private static string Digest(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
