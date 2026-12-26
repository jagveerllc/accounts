namespace Accounts.Domain.Billing;

/// <summary>A Stripe event the webhook has handled. Redeliveries of the same event ID are acknowledged and skipped.</summary>
public sealed class ProcessedStripeEvent
{
    private ProcessedStripeEvent()
    {
    }

    public string EventId { get; private set; } = string.Empty;

    public string Type { get; private set; } = string.Empty;

    public DateTime ProcessedAt { get; private set; }

    /// <summary>What happened, for support: <c>applied</c>, <c>ignored</c>, <c>unknown-workspace</c>, ...</summary>
    public string Outcome { get; private set; } = string.Empty;

    /// <summary>A charge whose refund and dispute both affected a credit pack. Review snapshots are never additive.</summary>
    public string? ReviewChargeId { get; private set; }

    public long? ReviewCents { get; private set; }

    public DateTime? ReviewedAt { get; private set; }

    public void RequireCreditReview(string chargeId, long cents)
    {
        ReviewChargeId = chargeId;
        ReviewCents = cents;
    }

    public static ProcessedStripeEvent Create(string eventId, string type, string outcome, DateTime now) =>
        new() { EventId = eventId, Type = type.Length > 100 ? type[..100] : type, Outcome = outcome, ProcessedAt = now };
}
