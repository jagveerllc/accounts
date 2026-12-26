using System.Globalization;
using Accounts.Application.Catalog;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;

namespace Accounts.Application.Billing;

public sealed record ProductNameDto(string Key, string Name);

/// <param name="UnitAmount">Stripe's price per seat (Team) or flat (Pro) per interval, in major units ("30.00"); null when Stripe has none.</param>
public sealed record PriceDto(
    string LookupKey, string Product, string ProductName, string Tier, string Interval, bool PerSeat, string? UnitAmount,
    string Currency, string IncludedUsageUsd, bool Available,
    string Name, string WorkspaceKind, IReadOnlyDictionary<string, string> Profiles, int Version,
    bool Custom, bool AddOn, bool Retired, IReadOnlyList<string> CompatibleWith,
    IReadOnlyDictionary<string, int> LimitIncreases);

public sealed record CreditPackDto(string Key, string CreditUsd, string? Price, string Currency, bool Available);

/// <summary>What can be bought, with Stripe's prices (saas-design.md 12.6 checkout, the in-app pricing page).</summary>
public sealed record PricingDto(
    bool Enabled, string Currency, string? ContactUrl, IReadOnlyList<ProductNameDto> Products, IReadOnlyList<PriceDto> Plans,
    IReadOnlyList<CreditPackDto> CreditPacks, string CatalogRevision);

public sealed record PlanItemDto(
    string LookupKey, string Product, string ProductName, string Tier, string Interval, int Quantity, string? UnitAmount,
    string IncludedUsageUsd);

/// <param name="Label">"Team · Chaox · Monthly" (saas-design.md 12.2).</param>
/// <param name="Products">Products covered (every product for All Apps).</param>
/// <param name="IncludedUsageUsd">Included usage per period from the items.</param>
public sealed record PlanDto(
    string Label, string Tier, bool AllApps, IReadOnlyList<string> Products, string Interval, int Seats,
    IReadOnlyList<PlanItemDto> Items, string IncludedUsageUsd);

/// <param name="Status">Stripe's status as last recorded (it reads <c>active</c> past a cancellation's period end until
/// Stripe's deletion event arrives; <paramref name="Ended"/> says whether the plan still runs).</param>
/// <param name="Entitled">The plan applies now (active, trialing, or past due within the grace period, and not set to
/// cancel at a period end that has passed).</param>
/// <param name="Retained">Higher items kept until <paramref name="RetainedUntil"/> after a decrease.</param>
/// <param name="Ended">The plan has ended and the workspace is on Free: set to cancel at its period end and that moment
/// has come (whatever Stripe's status says until its deletion event arrives), or ended by Stripe. It can't be resumed;
/// a new checkout subscribes again.</param>
/// <param name="EndedAt">When it ended (<see cref="WorkspaceBilling.EndedOn"/>); null while it runs.</param>
public sealed record SubscriptionDto(
    string Status, bool Entitled, PlanDto? Plan, DateTime? CurrentPeriodStart, DateTime? CurrentPeriodEnd,
    bool CancelAtPeriodEnd, bool PastDue, DateTime? GraceEndsAt, PlanDto? Pending, DateTime? PendingEffectiveAt,
    PlanDto? Retained, DateTime? RetainedUntil, bool Ended, DateTime? EndedAt);

/// <param name="Available">The workspace has a paid plan, so on-demand usage can be turned on (never on Free).</param>
/// <param name="BilledUsd">On-demand usage billed this period.</param>
public sealed record OnDemandDto(bool Available, bool Enabled, string SpendLimitUsd, string BilledUsd);

/// <param name="CanManage">Owners: plans, seats, cancel/resume, the customer portal.</param>
/// <param name="CanAddSeats">Owners and Admins (Admins only add seats, saas-design.md 12.5).</param>
/// <param name="CanBuyCredit">Owners and Admins, on any tier.</param>
/// <param name="CanSetSpendLimit">Owners and Admins, on a paid plan.</param>
/// <param name="CanViewInvoices">Owners and Admins, even after paid access ends.</param>
public sealed record BillingPermissionsDto(
    bool CanManage, bool CanAddSeats, bool CanBuyCredit, bool CanSetSpendLimit, bool CanViewInvoices);

/// <summary>A second subscription that is being or was cancelled automatically (shown while pending and for 30 days after).</summary>
/// <param name="Status"><c>pending</c> (refund and cancellation being retried) or <c>cancelled</c>.</param>
public sealed record DuplicateSubscriptionDto(string SubscriptionId, DateTime DetectedAt, string Status, bool Refunded, DateTime? CanceledAt);

/// <param name="Tier">The paid tier this workspace can buy: <c>pro</c> (Personal) or <c>team</c> (Team).</param>
/// <param name="IncludedUsageUsd">The usage the workspace includes each period, on Free too: a plan's comes on top of Free's.</param>
public sealed record BillingDto(
    string WorkspaceId, string Kind, bool Enabled, string Tier, BillingPermissionsDto Permissions,
    SubscriptionDto? Subscription, OnDemandDto OnDemand, string CreditUsd, string IncludedUsageUsd, int BillableMembers, bool HasCustomer,
    string? ContactUrl, DuplicateSubscriptionDto? DuplicateSubscription = null);

public sealed record RedirectDto(string Url);

public sealed record InvoiceLineDto(string Description, string Amount, bool Proration);

/// <param name="Exists">False when there is no upcoming invoice (no subscription, or it ends at the period end).</param>
public sealed record UpcomingInvoiceDto(bool Exists, string? AmountDue, string Currency, DateTime? NextPaymentAt, IReadOnlyList<InvoiceLineDto> Lines);

/// <param name="When"><c>now</c> (prorated and invoiced at once), <c>renewal</c> (at the period end) or <c>none</c>.</param>
/// <param name="AmountDueNow">Estimated invoice total including any tax, discounts and credit (<c>now</c>).</param>
/// <param name="NextInvoice">The renewal invoice after the change (<c>renewal</c>), an estimate.</param>
public sealed record PlanChangePreviewDto(
    string When, PlanDto? Target, string? AmountDueNow, string? NextInvoice, string Currency, DateTime? EffectiveAt,
    string? Proration, string PreviewRevision);

/// <summary>A requested plan: All Apps or products, an interval, and seats (Team).</summary>
public sealed record PlanRequest(IReadOnlyList<string>? Products, string? Interval, int? Seats,
    string? PreviewRevision = null, IReadOnlyList<string>? LookupKeys = null, string? CatalogRevision = null);

/// <summary>Formatting shared by the billing DTOs.</summary>
public static class BillingFormat
{
    /// <summary>Cents as major units with two places ("20.00").</summary>
    public static string Cents(long cents) => (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture);

    public static string? UnitAmount(StripePrice? price) =>
        price?.UnitAmountCents is { } cents ? Cents(cents)
        : price?.UnitAmountDecimal is { } exact ? (exact / 100m).ToString("0.00##", CultureInfo.InvariantCulture)
        : null;

    public static string TierName(string tier) => tier switch
    {
        Tiers.Pro => "Pro",
        Tiers.Team => "Team",
        Tiers.Enterprise => "Enterprise",
        _ => "Free"
    };

    public static string IntervalName(BillingInterval interval) => interval == BillingInterval.Yearly ? "Yearly" : "Monthly";

    public static PlanDto? Plan(IReadOnlyList<PlanItem>? items, ProductCatalog catalog, PriceBook prices)
    {
        if (items is null || PlanShape.Of(items, catalog) is not { } shape)
            return null;
        var definitions = items
            .Select(i => (Item: i, Definition: catalog.Billing.FindItem(i.Item)))
            .Where(x => x.Definition is not null)
            .ToList();
        var tier = definitions.Select(x => x.Definition!.Tier).OrderByDescending(Tiers.Rank).First();
        var custom = definitions.Any(x => x.Definition!.Custom);
        var names = string.Join(" + ", (shape.AllApps ? new[] { "All Apps" } : [])
            .Concat(shape.Products.Select(catalog.ProductName)));
        var included = PlanCalculator.FromItems(items, catalog)?.IncludedUsageMicros ?? 0;
        return new PlanDto(
            custom
                ? string.Join(" + ", definitions.Select(x => x.Definition!.Name ?? catalog.ProductName(x.Definition!.Product))) +
                    " · " + IntervalName(shape.Interval)
                : $"{TierName(tier)} · {names} · {IntervalName(shape.Interval)}",
            tier,
            shape.AllApps,
            shape.CoveredProducts(catalog),
            BillingCatalog.IntervalKey(shape.Interval),
            shape.Seats,
            definitions.Select(x => new PlanItemDto(
                x.Definition!.Key, x.Definition.Product, catalog.ProductName(x.Definition.Product), x.Definition.Tier,
                BillingCatalog.IntervalKey(x.Definition.Interval), x.Item.Quantity, UnitAmount(prices.Find(x.Definition.Key)),
                Money.FormatUsd(x.Definition.IncludedUsageMicros))).ToList(),
            Money.FormatUsd(included));
    }

    public static PricingDto Pricing(bool enabled, ProductCatalog catalog, PriceBook prices)
    {
        var billing = catalog.Billing;
        return new PricingDto(
            enabled,
            billing.Currency,
            billing.ContactUrl,
            catalog.Products.Values.Select(p => new ProductNameDto(p.Key, p.Name)).ToList(),
            billing.Items.Values
                .OrderBy(i => i.IsAllApps ? 1 : 0).ThenBy(i => i.Product, StringComparer.Ordinal)
                .ThenBy(i => Tiers.Rank(i.Tier)).ThenBy(i => i.Interval)
                .Select(i =>
                {
                    var price = prices.Find(i.Key);
                    var label = i.Name ?? catalog.ProductName(i.Product);
                    return new PriceDto(i.Key, i.Product, label, i.Tier,
                        BillingCatalog.IntervalKey(i.Interval), i.PerSeat, UnitAmount(price), price?.Currency ?? billing.Currency,
                        Money.FormatUsd(i.IncludedUsageMicros), price is not null && !i.Retired,
                        label, i.WorkspaceKind, catalog.ProfilesOf(i), i.Version, i.Custom, i.AddOn, i.Retired,
                        i.CompatibleWith, i.LimitIncreases);
                })
                .ToList(),
            billing.CreditPacks.Values.Select(p =>
            {
                var price = prices.Find(p.Key);
                return new CreditPackDto(p.Key, Money.FormatUsd(p.CreditMicros), UnitAmount(price),
                    price?.Currency ?? billing.Currency, price is not null);
            }).ToList(), catalog.Revision);
    }
}
