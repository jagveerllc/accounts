namespace Accounts.Application.Billing;

/// <summary>
/// An accepted refund can still fail. Only complete the obligation when the provider reports the entire
/// payment returned. Never send money while an earlier refund is unresolved.
/// </summary>
internal static class AutomaticRefund
{
    public static async Task EnsureAsync(IBillingGateway gateway, string intent, long? paidCents, string? currency,
        Func<long, Task> request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(intent) || paidCents is not > 0 || string.IsNullOrWhiteSpace(currency))
            throw new BillingProviderException("Could not verify the original payment for the refund.");

        var remaining = await RemainingAsync();
        if (remaining == 0) return;
        await request(remaining);
        if (await RemainingAsync() != 0)
            throw new BillingProviderException("The provider has not confirmed the full refund.");

        async Task<long> RemainingAsync()
        {
            var remainingCents = paidCents.Value;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? charge = null;
            foreach (var refund in await gateway.ListRefundsAsync(intent, ct))
            {
                charge ??= refund.ChargeId;
                if (string.IsNullOrWhiteSpace(refund.Id) || !seen.Add(refund.Id) ||
                    string.IsNullOrWhiteSpace(charge) || charge != refund.ChargeId ||
                    refund.Currency != currency || refund.AmountCents <= 0)
                    throw new BillingProviderException("The payment's refund records need reconciliation.");
                if (refund.Status is "failed" or "canceled") continue;
                if (refund.Status != "succeeded" || refund.AmountCents > remainingCents)
                    throw new BillingProviderException("The payment's refund is pending or inconsistent.");
                remainingCents -= refund.AmountCents;
            }
            return remainingCents;
        }
    }
}
