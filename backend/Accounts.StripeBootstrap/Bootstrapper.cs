using System.Globalization;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Domain.Billing;
using Accounts.Infrastructure.Stripe;
using Stripe;

namespace Accounts.StripeBootstrap;

/// <param name="Catalog">The catalog file's billing section.</param>
/// <param name="DryRun">Read only; print what would change.</param>
/// <param name="ReplaceChanged">A price whose amount, interval or product differs from the catalog gets a new price that takes over the lookup key (existing subscriptions keep the old price).</param>
/// <param name="WebhookUrl">Also create (or update) the webhook endpoint, e.g. https://account.jagveer.com/api/stripe/webhook.</param>
/// <param name="PortalReturnUrl">The customer portal's default return URL, e.g. https://account.jagveer.com/.</param>
public sealed record BootstrapOptions(
    ProductCatalog Catalog, bool DryRun, bool ReplaceChanged, string? WebhookUrl, string? PortalReturnUrl);

/// <summary>
/// Makes a Stripe account match the catalog, idempotently: products (fixed IDs <c>jagveer_{product}</c>), the
/// on-demand meter, prices by lookup key (metadata <c>catalog_item</c>), a customer portal configuration that only
/// handles invoices, payment methods and billing details, and optionally the webhook endpoint. Running it again
/// changes nothing unless the catalog changed.
/// </summary>
public sealed class Bootstrapper
{
    public const string ManagedBy = "accounts-stripe-bootstrap";

    private readonly StripeClient _stripe;
    private readonly TextWriter _out;

    public Bootstrapper(StripeClient stripe, TextWriter output)
    {
        _stripe = stripe;
        _out = output;
    }

    public sealed record Result(int Created, int Updated, int Unchanged, int Differs, string? MeterId, string? PortalConfigurationId,
        string? WebhookEndpointId, string? WebhookSecret);

    private int _created, _updated, _unchanged, _differs;

    public async Task<Result> RunAsync(BootstrapOptions options, CancellationToken cancellationToken = default)
    {
        var billing = options.Catalog.Billing;
        if (billing.IsEmpty)
            throw new InvalidOperationException("The catalog has no Billing:Items.");

        var products = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var product in billing.Items.Values.Where(i => !i.Retired).Select(i => i.Product).Distinct().Order(StringComparer.Ordinal))
            products[product] = await EnsureProductAsync(ProductId(product, options.Catalog.InstallationId), options.Catalog.ProductName(product), product, options, cancellationToken);
        if (billing.CreditPacks.Count > 0)
            products["credit"] = await EnsureProductAsync(ProductId("credit", options.Catalog.InstallationId), "Credit", "credit", options, cancellationToken);

        string? meterId = null;
        if (billing.OnDemand is { } onDemand)
        {
            products["on-demand"] = await EnsureProductAsync(ProductId("on-demand", options.Catalog.InstallationId), "On-demand usage", "on-demand", options, cancellationToken);
            meterId = await EnsureMeterAsync(onDemand.MeterEventName, options, cancellationToken);
        }

        foreach (var item in billing.Items.Values.Where(i => !i.Retired))
        {
            await EnsurePriceAsync(new DesiredPrice(item.Key, products[item.Product], billing.Currency, Cents(item.UnitAmountMicros, item.Key),
                IntervalOf(item.Interval), Metered: false, Nickname: item.Custom ? $"{item.Name} · {BillingFormat.IntervalName(item.Interval)}" :
                    $"{BillingFormat.TierName(item.Tier)} · {options.Catalog.ProductName(item.Product)} · {BillingFormat.IntervalName(item.Interval)}"),
                meterId, options, cancellationToken);
        }
        foreach (var pack in billing.CreditPacks.Values)
        {
            await EnsurePriceAsync(new DesiredPrice(pack.Key, products["credit"], billing.Currency, Cents(pack.PriceMicros, pack.Key), null, false,
                $"{(pack.CreditMicros / 1_000_000m).ToString("0.##", CultureInfo.InvariantCulture)} USD credit"), meterId, options, cancellationToken);
        }
        if (billing.OnDemand is { } od)
        {
            foreach (var (interval, key) in od.PriceKeys)
                await EnsurePriceAsync(new DesiredPrice(key, products["on-demand"], billing.Currency, 1, IntervalOf(interval), Metered: true,
                    $"On-demand usage · {BillingFormat.IntervalName(interval)}"), meterId, options, cancellationToken);
        }

        var portal = await EnsurePortalAsync(options, cancellationToken);
        var (webhookId, webhookSecret) = options.WebhookUrl is null ? (null, null) : await EnsureWebhookAsync(options, cancellationToken);
        return new Result(_created, _updated, _unchanged, _differs, meterId, portal, webhookId, webhookSecret);
    }

    public static string ProductId(string product, string? installationId = null) =>
        installationId == null ? "jagveer_" + product.Replace('-', '_') : $"accounts.{installationId}.{product}";

    private static string Manager(BootstrapOptions options) =>
        options.Catalog.InstallationId is { } id ? $"{ManagedBy}/{id}" : ManagedBy;

    private void CheckOwnership(string resource, string? owner, BootstrapOptions options)
    {
        if (options.Catalog.InstallationId == null || owner == Manager(options))
            return;
        Report("differs", $"{resource} is not owned by this installation.");
        throw new InvalidOperationException($"Choose an unused key for {resource} before provisioning this installation.");
    }

    public static string IntervalOf(BillingInterval interval) => interval == BillingInterval.Yearly ? "year" : "month";

    private static long Cents(long micros, string key) =>
        micros % 10_000 == 0 ? micros / 10_000 : throw new InvalidOperationException($"{key}: the price isn't a whole number of cents.");

    private void Report(string action, string what)
    {
        switch (action)
        {
            case "create": _created++; break;
            case "update": _updated++; break;
            case "ok": _unchanged++; break;
            case "differs": _differs++; break;
        }
        _out.WriteLine($"  {action,-8} {what}");
    }

    private async Task<string> EnsureProductAsync(string id, string name, string catalogProduct, BootstrapOptions options, CancellationToken ct)
    {
        Product? existing;
        try
        {
            existing = await _stripe.V1.Products.GetAsync(id, null, null, ct);
        }
        catch (StripeException ex) when (ex.StripeError?.Code == "resource_missing")
        {
            existing = null;
        }

        if (existing != null)
            CheckOwnership(id, existing.Metadata?.GetValueOrDefault("managed_by"), options);
        var metadata = new Dictionary<string, string> { ["catalog_product"] = catalogProduct, ["managed_by"] = Manager(options) };
        if (existing is null)
        {
            Report("create", $"product {id} ({name})");
            if (!options.DryRun)
                await _stripe.V1.Products.CreateAsync(new ProductCreateOptions { Id = id, Name = name, Metadata = metadata }, null, ct);
        }
        else if (existing.Name != name || !existing.Active)
        {
            Report("update", $"product {id} ({name})");
            if (!options.DryRun)
                await _stripe.V1.Products.UpdateAsync(id, new ProductUpdateOptions { Name = name, Active = true, Metadata = metadata }, null, ct);
        }
        else
        {
            Report("ok", $"product {id}");
        }
        return id;
    }

    private async Task<string?> EnsureMeterAsync(string eventName, BootstrapOptions options, CancellationToken ct)
    {
        var meters = await _stripe.V1.Billing.Meters.ListAsync(new global::Stripe.Billing.MeterListOptions { Limit = 100 }, null, ct);
        if (meters.Data.FirstOrDefault(m => m.EventName == eventName) is { } meter)
        {
            Report(meter.Status == "active" ? "ok" : "differs", $"meter {eventName} ({meter.Id}, {meter.Status})");
            return meter.Id;
        }
        Report("create", $"meter {eventName} (sum of value, by stripe_customer_id)");
        if (options.DryRun)
            return null;
        var created = await _stripe.V1.Billing.Meters.CreateAsync(new global::Stripe.Billing.MeterCreateOptions
        {
            DisplayName = "On-demand usage (cents)",
            EventName = eventName,
            DefaultAggregation = new global::Stripe.Billing.MeterDefaultAggregationOptions { Formula = "sum" },
            CustomerMapping = new global::Stripe.Billing.MeterCustomerMappingOptions { Type = "by_id", EventPayloadKey = "stripe_customer_id" },
            ValueSettings = new global::Stripe.Billing.MeterValueSettingsOptions { EventPayloadKey = "value" }
        }, null, ct);
        return created.Id;
    }

    /// <param name="Interval"><c>month</c> or <c>year</c>; null for a one-time price.</param>
    public sealed record DesiredPrice(string LookupKey, string ProductId, string Currency, long UnitAmountCents, string? Interval, bool Metered, string Nickname);

    /// <summary>True when an existing price already is <paramref name="desired"/> (amount, currency, product, interval, usage type).</summary>
    public static bool Matches(Price price, DesiredPrice desired, string? meterId) =>
        price.Active &&
        price.UnitAmount == desired.UnitAmountCents &&
        string.Equals(price.Currency, desired.Currency, StringComparison.OrdinalIgnoreCase) &&
        (price.ProductId ?? price.Product?.Id) == desired.ProductId &&
        price.Recurring?.Interval == desired.Interval &&
        (price.Recurring is null || price.Recurring.IntervalCount == 1) &&
        (price.Recurring?.UsageType == "metered") == desired.Metered &&
        (!desired.Metered || meterId is null || price.Recurring?.Meter == meterId);

    private async Task EnsurePriceAsync(DesiredPrice desired, string? meterId, BootstrapOptions options, CancellationToken ct)
    {
        var existing = (await _stripe.V1.Prices.ListAsync(new PriceListOptions { LookupKeys = [desired.LookupKey], Limit = 1 }, null, ct))
            .Data.FirstOrDefault(p => p.LookupKey == desired.LookupKey);
        var describe = $"price {desired.LookupKey}: {(desired.UnitAmountCents / 100m).ToString("0.00", CultureInfo.InvariantCulture)} {desired.Currency}" +
                       (desired.Interval is null ? "" : $" / {desired.Interval}") + (desired.Metered ? " per unit, metered" : "");
        if (existing != null)
            CheckOwnership(desired.LookupKey, existing.Metadata?.GetValueOrDefault("managed_by"), options);
        if (existing is not null && Matches(existing, desired, meterId))
        {
            Report("ok", describe);
            return;
        }
        if (existing is not null && options.Catalog.Billing.FindItem(desired.LookupKey)?.Custom == true)
        {
            Report("differs", $"{describe} changed. Retire the old price and provision a new version with a new lookup key.");
            return;
        }
        if (existing is not null && !options.ReplaceChanged)
        {
            Report("differs", $"{describe} (Stripe has {existing.Id}: {existing.UnitAmount} {existing.Currency}" +
                              $"{(existing.Recurring is null ? "" : " / " + existing.Recurring.Interval)}; run with --replace-changed to move the lookup key to a new price)");
            return;
        }

        Report("create", existing is null ? describe : $"{describe} (replaces {existing.Id}; its subscriptions keep it)");
        if (options.DryRun)
            return;
        if (desired.Metered && meterId is null)
            throw new InvalidOperationException("The on-demand meter is missing.");
        var created = await _stripe.V1.Prices.CreateAsync(new PriceCreateOptions
        {
            LookupKey = desired.LookupKey,
            TransferLookupKey = existing is null ? null : true,
            Product = desired.ProductId,
            Currency = desired.Currency,
            UnitAmount = desired.UnitAmountCents,
            Nickname = desired.Nickname,
            Recurring = desired.Interval is null
                ? null
                : new PriceRecurringOptions
                {
                    Interval = desired.Interval,
                    UsageType = desired.Metered ? "metered" : "licensed",
                    Meter = desired.Metered ? meterId : null
                },
            Metadata = new Dictionary<string, string> { ["catalog_item"] = desired.LookupKey, ["managed_by"] = Manager(options) }
        }, new RequestOptions
        {
            // With the price it replaces: changing A to B and back to A within a day must not replay the first answer.
            IdempotencyKey = $"bootstrap-{desired.LookupKey}-{desired.UnitAmountCents}-{desired.Interval}-{desired.Currency}-{existing?.Id ?? "new"}"
        }, ct);
        var now = (await _stripe.V1.Prices.ListAsync(new PriceListOptions { LookupKeys = [desired.LookupKey], Limit = 1 }, null, ct)).Data.FirstOrDefault();
        if (now?.Id != created.Id)
            Report("differs", $"{describe} was created as {created.Id}, but its lookup key is on {now?.Id ?? "no price"}. Run this again");
    }

    /// <summary>The portal handles invoices, payment methods and billing details only; plan changes happen in the account center.</summary>
    private async Task<string?> EnsurePortalAsync(BootstrapOptions options, CancellationToken ct)
    {
        var features = new global::Stripe.BillingPortal.ConfigurationFeaturesOptions
        {
            InvoiceHistory = new global::Stripe.BillingPortal.ConfigurationFeaturesInvoiceHistoryOptions { Enabled = true },
            PaymentMethodUpdate = new global::Stripe.BillingPortal.ConfigurationFeaturesPaymentMethodUpdateOptions { Enabled = true },
            CustomerUpdate = new global::Stripe.BillingPortal.ConfigurationFeaturesCustomerUpdateOptions
            {
                Enabled = true,
                AllowedUpdates = ["name", "email", "address", "phone", "tax_id"]
            },
            SubscriptionCancel = new global::Stripe.BillingPortal.ConfigurationFeaturesSubscriptionCancelOptions { Enabled = false },
            SubscriptionUpdate = new global::Stripe.BillingPortal.ConfigurationFeaturesSubscriptionUpdateOptions { Enabled = false }
        };
        var metadata = new Dictionary<string, string> { ["managed_by"] = Manager(options) };
        var configurations = await _stripe.V1.BillingPortal.Configurations.ListAsync(
            new global::Stripe.BillingPortal.ConfigurationListOptions { Active = true, Limit = 100 }, null, ct);
        if (configurations.Data.FirstOrDefault(c => c.Metadata?.GetValueOrDefault("managed_by") == Manager(options)) is { } existing)
        {
            Report("update", $"customer portal configuration {existing.Id} (invoices, payment methods, billing details)");
            if (!options.DryRun)
                await _stripe.V1.BillingPortal.Configurations.UpdateAsync(existing.Id, new global::Stripe.BillingPortal.ConfigurationUpdateOptions
                {
                    Features = features,
                    DefaultReturnUrl = options.PortalReturnUrl,
                    Metadata = metadata
                }, null, ct);
            return existing.Id;
        }
        Report("create", "customer portal configuration (invoices, payment methods, billing details; no plan changes or cancellation)");
        if (options.DryRun)
            return null;
        var created = await _stripe.V1.BillingPortal.Configurations.CreateAsync(new global::Stripe.BillingPortal.ConfigurationCreateOptions
        {
            Name = options.Catalog.InstallationId is { } portalId ? $"{portalId} account" : "Jagveer account",
            Features = features,
            DefaultReturnUrl = options.PortalReturnUrl,
            Metadata = metadata
        }, null, ct);
        return created.Id;
    }

    private async Task<(string? Id, string? Secret)> EnsureWebhookAsync(BootstrapOptions options, CancellationToken ct)
    {
        var events = HandleStripeEventCommandHandler.HandledTypes.ToList();
        var endpoints = await _stripe.V1.WebhookEndpoints.ListAsync(new WebhookEndpointListOptions { Limit = 100 }, null, ct);
        if (endpoints.Data.FirstOrDefault(e => e.Url == options.WebhookUrl) is { } existing)
        {
            CheckOwnership(existing.Id, existing.Metadata?.GetValueOrDefault("managed_by"), options);
            if (existing.ApiVersion is { } version && version != StripeApi.Version)
                _out.WriteLine($"  warning  webhook endpoint {existing.Id} uses API version {version}; this build expects {StripeApi.Version}. " +
                               "Create a new endpoint (the version can't be changed) and delete the old one.");
            var disabled = existing.Status == "disabled";
            var same = !disabled && existing.EnabledEvents?.Order().SequenceEqual(events.Order()) == true;
            Report(same ? "ok" : "update", $"webhook endpoint {existing.Id} {existing.Url}" +
                                           (disabled ? " (disabled: Stripe sends it nothing, and this turns it on again)" : ""));
            if (!same && !options.DryRun)
                await _stripe.V1.WebhookEndpoints.UpdateAsync(existing.Id,
                    new WebhookEndpointUpdateOptions { EnabledEvents = events, Disabled = false }, null, ct);
            return (existing.Id, null);
        }
        Report("create", $"webhook endpoint {options.WebhookUrl} (API version {StripeApi.Version}; {string.Join(", ", events)})");
        if (options.DryRun)
            return (null, null);
        var created = await _stripe.V1.WebhookEndpoints.CreateAsync(new WebhookEndpointCreateOptions
        {
            Url = options.WebhookUrl,
            EnabledEvents = events,
            ApiVersion = StripeApi.Version,
            Description = options.Catalog.InstallationId is { } id ? $"{id} accounts" : "Jagveer control plane (accounts)",
            Metadata = new Dictionary<string, string> { ["managed_by"] = Manager(options) }
        }, null, ct);
        return (created.Id, created.Secret);
    }
}
