using Accounts.Application.Common;

namespace Accounts.Application.Commerce;

/// <summary>One payment of a creator's offer, or an order without one. Amounts are in the currency's smallest unit.</summary>
/// <param name="Bought">The person bought it; otherwise they are its creator.</param>
/// <param name="CreatorShare">What the creator gets of it, and <paramref name="Transferred"/> so far; null for the buyer.</param>
public sealed record MarketplaceOrderRecord(
    Guid Id, bool Bought, string Product, string Resource, string Kind, string Label, DateTime CreatedAt, bool Closed,
    DateTime? PaidAt, string? Currency, long? Gross, long? Tax, long? Refunded, long? Disputed,
    string? TaxRegion, long? CreatorShare, long? Transferred, DateTime? RefundRequestedAt,
    int? Revision, string? Version, string? License, string? TermsVersion, bool? Adult, string? BuyerCountry);

/// <summary>A person's creator enrollment.</summary>
public sealed record MarketplaceCreatorRecord(string Country, string? StripeAccount, bool Suspended, DateTime CreatedAt);

/// <summary>A payout from a creator's Stripe balance to their bank.</summary>
public sealed record MarketplacePayoutRecord(
    string Id, long Amount, string Currency, string Status, DateTime Arrival, string? Failure);

public sealed record MarketplaceApplicationRecord(string Status, int Revision, string Terms, string TermsUrl,
    string Description, string Country, DateTime SubmittedAt, DateTime UpdatedAt, string? Reason);

public sealed record MarketplaceConsentRecord(int Revision, string Terms, string TermsUrl, string Country,
    bool Adult, bool OwnsRights, bool AcceptsTerms, DateTime AcceptedAt, System.Text.Json.JsonElement Policy);

public sealed record MarketplaceRevisionRecord(Guid Listing, string Product, string Resource, string WorkspaceId,
    string ArtifactType, string Kind, string Version, string Label, long AmountUsdCents,
    int Revision, string Action, DateTime CreatedAt, string? CurrentState, string? Reason);

public sealed record MarketplaceSupportRecord(Guid OrderId, int Revision, string Reason, string Message,
    string Status, string? Response, DateTime UpdatedAt, DateTime? DueAt);

public sealed record MarketplaceQuoteRecord(Guid Listing, string Product, string Resource, int Revision,
    int PolicyRevision, DateTime ExpiresAt);

/// <summary>What waits for an operator of the creator marketplace.</summary>
/// <param name="Payments">On hold, for a decision.</param>
/// <param name="Unsettled">Transfers, checkouts, seller accounts and events that got no usable answer from Stripe.</param>
/// <param name="Short">Creators' shares that the operator's Stripe balance doesn't cover.</param>
/// <param name="CaseDue">When the first open order case is due.</param>
/// <param name="LastUrgent">When the newest open case, refund request or dispute came in or changed: those have a deadline.</param>
public sealed record MarketplaceWaiting(int Applications, int Listings, int Cases, int Payments, int Unsettled, int Short,
    DateTime? CaseDue, DateTime? LastUrgent);

/// <summary>
/// What the rest of the control plane reads from the marketplace's own tables, which aren't part of the entity model:
/// its backlogs for <c>GET /metrics</c>, and a person's records for their data export.
/// </summary>
public interface IMarketplaceRecords
{
    /// <summary>The marketplace's outboxes; none while it is off.</summary>
    Task<IReadOnlyList<OutboxBacklog>> BacklogAsync(CancellationToken cancellationToken);

    /// <summary>What an operator has to look at; null while creators can't sell here.</summary>
    Task<MarketplaceWaiting?> WaitingAsync(CancellationToken cancellationToken);

    /// <summary>The person's purchases and sales, oldest first, also when the marketplace was turned off since.</summary>
    IAsyncEnumerable<MarketplaceOrderRecord> OrdersAsync(string accountId);

    Task<MarketplaceCreatorRecord?> CreatorAsync(string accountId, CancellationToken cancellationToken);

    /// <summary>The creator's payouts seen so far, oldest first.</summary>
    IAsyncEnumerable<MarketplacePayoutRecord> PayoutsAsync(string accountId);

    Task<MarketplaceApplicationRecord?> ApplicationAsync(string accountId, CancellationToken cancellationToken);
    IAsyncEnumerable<MarketplaceConsentRecord> ConsentsAsync(string accountId);
    IAsyncEnumerable<MarketplaceRevisionRecord> RevisionsAsync(string accountId);
    IAsyncEnumerable<MarketplaceSupportRecord> SupportAsync(string accountId);
    IAsyncEnumerable<MarketplaceQuoteRecord> QuotesAsync(string accountId);
}
