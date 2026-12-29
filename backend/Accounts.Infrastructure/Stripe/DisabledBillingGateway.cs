using Accounts.Application.Billing;

namespace Accounts.Infrastructure.Stripe;

/// <summary><c>Billing:Provider=none</c>: nothing may call Stripe (the handlers refuse before they would).</summary>
public sealed class DisabledBillingGateway : IBillingGateway
{
    private static Exception Off() => new InvalidOperationException("Billing is off (Billing:Provider=none).");

    public Task<IReadOnlyList<StripePrice>> GetPricesAsync(IReadOnlyCollection<string> lookupKeys, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<StripePrice>>([]);

    public Task<string?> FindMeterIdAsync(string eventName, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    public Task<string> CreateCustomerAsync(string workspaceId, string name, string? email, CancellationToken cancellationToken) => throw Off();

    public Task<StripeCustomer?> GetCustomerAsync(string customerId, CancellationToken cancellationToken) => throw Off();

    public Task UpdateCustomerAsync(string customerId, string? name, string? email, CancellationToken cancellationToken) => throw Off();

    public Task DeleteCustomerAsync(string customerId, CancellationToken cancellationToken) => throw Off();

    public Task<StartedCheckout> CreateSubscriptionCheckoutAsync(SubscriptionCheckout checkout, CancellationToken cancellationToken) => throw Off();

    public Task<bool> ExpireCheckoutSessionAsync(string id, CancellationToken cancellationToken) => throw Off();

    public Task<IReadOnlyList<string>> ListOpenCheckoutSessionsAsync(string customerId, CancellationToken cancellationToken) => throw Off();

    public Task<IReadOnlyList<StripeInvoicePayment>> GetLatestInvoicePaymentsAsync(
        string subscriptionId, DateTime detectedAt, CancellationToken cancellationToken) =>
        throw Off();

    public Task<IReadOnlyList<StripeRefund>> ListRefundsAsync(string paymentIntentId, CancellationToken cancellationToken) => throw Off();

    public Task RefundSubscriptionPaymentAsync(
        string subscriptionId, string paymentIntentId, long amountCents, string reason, CancellationToken cancellationToken) => throw Off();

    public Task RefundCheckoutPaymentAsync(string sessionId, string paymentIntentId, long amountCents, CancellationToken cancellationToken) =>
        throw Off();

    public Task CancelSubscriptionNowAsync(string subscriptionId, CancellationToken cancellationToken) => throw Off();

    public Task<StripeInvoice?> GetInvoiceAsync(string id, CancellationToken cancellationToken) => throw Off();

    public Task<StripeCharge?> GetChargeAsync(string id, CancellationToken cancellationToken) => throw Off();

    public Task<StripeDispute?> GetDisputeAsync(string id, CancellationToken cancellationToken) => throw Off();
    public Task<IReadOnlyList<StripeDispute>> ListDisputesAsync(string chargeId, CancellationToken cancellationToken) => throw Off();

    public Task<string> CreatePaymentCheckoutAsync(PaymentCheckout checkout, CancellationToken cancellationToken) => throw Off();

    public Task<StripeCheckoutSession?> GetCheckoutSessionAsync(string id, CancellationToken cancellationToken) => throw Off();

    public Task<StripeSubscription?> GetSubscriptionAsync(string id, CancellationToken cancellationToken) => throw Off();

    public Task<StripeSubscription> UpdateSubscriptionAsync(string id, SubscriptionUpdate update, CancellationToken cancellationToken) => throw Off();

    public Task<InvoicePreview?> PreviewInvoiceAsync(
        string customerId, string subscriptionId, SubscriptionUpdate? change, bool recurringEstimate, CancellationToken cancellationToken) => throw Off();

    public Task<string> CreatePortalSessionAsync(string customerId, string returnUrl, CancellationToken cancellationToken) => throw Off();

    public Task<IReadOnlyList<StripeInvoiceSummary>> ListInvoicesAsync(string customerId, int limit, CancellationToken cancellationToken) => throw Off();

    public Task ReportMeterEventAsync(
        string eventName, string customerId, long value, string identifier, DateTime timestamp, CancellationToken cancellationToken) => throw Off();

    public Task<decimal> GetMeterTotalAsync(
        string meterId, string customerId, DateTime start, DateTime end, CancellationToken cancellationToken) => throw Off();
}
