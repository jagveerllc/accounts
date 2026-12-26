using Accounts.Application.Common;

namespace Accounts.Application.Commerce;

/// <summary>One payment of a creator's offer, or an order without one. Amounts are in the currency's smallest unit.</summary>
/// <param name="Bought">The person bought it; otherwise they are its creator.</param>
/// <param name="CreatorShare">What the creator gets of it, and <paramref name="Transferred"/> so far; null for the buyer.</param>
public sealed record MarketplaceOrderRecord(
    Guid Id, bool Bought, string Product, string Resource, string Kind, string Label, DateTime CreatedAt, bool Closed,
    DateTime? PaidAt, string? Currency, long? Gross, long? Tax, long? Refunded, long? Disputed,
    long? CreatorShare, long? Transferred, DateTime? RefundRequestedAt);

/// <summary>A person's creator enrollment.</summary>
public sealed record MarketplaceCreatorRecord(string Country, string? StripeAccount, bool Suspended, DateTime CreatedAt);

/// <summary>A payout from a creator's Stripe balance to their bank.</summary>
public sealed record MarketplacePayoutRecord(
    string Id, long Amount, string Currency, string Status, DateTime Arrival, string? Failure);

/// <summary>
/// What the rest of the control plane reads from the marketplace's own tables, which aren't part of the entity model:
/// its backlogs for <c>GET /metrics</c>, and a person's records for their data export.
/// </summary>
public interface IMarketplaceRecords
{
    /// <summary>The marketplace's outboxes; none while it is off.</summary>
    Task<IReadOnlyList<OutboxBacklog>> BacklogAsync(CancellationToken cancellationToken);

    /// <summary>The person's purchases and sales, oldest first, also when the marketplace was turned off since.</summary>
    IAsyncEnumerable<MarketplaceOrderRecord> OrdersAsync(string accountId);

    Task<MarketplaceCreatorRecord?> CreatorAsync(string accountId, CancellationToken cancellationToken);

    /// <summary>The creator's payouts seen so far, oldest first.</summary>
    IAsyncEnumerable<MarketplacePayoutRecord> PayoutsAsync(string accountId);
}
