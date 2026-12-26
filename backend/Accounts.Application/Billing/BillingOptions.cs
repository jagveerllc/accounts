namespace Accounts.Application.Billing;

public enum BillingProvider
{
    /// <summary>No billing: every workspace is on Free without limits (<see cref="BillingOptions.FreeLimits"/>), and the billing endpoints say so.</summary>
    None,

    /// <summary>Stripe subscriptions, Checkout, the customer portal, webhooks and meters.</summary>
    Stripe
}

/// <summary>The <c>Billing</c> configuration section (Stripe's own settings are under <c>Stripe</c>).</summary>
public sealed class BillingOptions
{
    public const string SectionName = "Billing";

    public BillingProvider Provider { get; set; } = BillingProvider.None;

    /// <summary>
    /// Without billing: keep Free's limits and included usage as the catalog has them. Default false: every workspace gets
    /// what the catalog gives Enterprise, and unlimited usage (<see cref="Catalog.WithoutBilling"/>).
    /// </summary>
    public bool FreeLimits { get; set; }

    /// <summary>How long a past-due subscription keeps its entitlements before the workspace drops to Free. Default 7 days.</summary>
    public TimeSpan PastDueGracePeriod { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How long before the period end a pending decrease is applied to Stripe (without proration), so the renewal
    /// invoice already has the lower values. Entitlements keep the higher values until the period ends. Default 1 hour.
    /// </summary>
    public TimeSpan PendingChangeLead { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How often the billing worker runs (pending changes, meter events, claim refreshes). Default 1 minute.</summary>
    public TimeSpan WorkerInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long after a period ends its meter total is compared with the ledger. Default 2 hours.</summary>
    public TimeSpan ReconcileDelay { get; set; } = TimeSpan.FromHours(2);

    public bool Enabled => Provider == BillingProvider.Stripe;
}
