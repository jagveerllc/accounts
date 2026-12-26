using Accounts.Domain.Common;

namespace Accounts.Domain.Billing;

/// <summary>Which of a Stripe customer's details a <see cref="BillingCustomerUpdate"/> is about.</summary>
public enum BillingCustomerField
{
    /// <summary>The billing name: a Team's name, or the person's name for a Personal workspace.</summary>
    Name,

    /// <summary>The billing email, where invoices and receipts go: an Owner's email.</summary>
    Email
}

/// <summary>
/// Outbox row: something the workspace's Stripe customer was made from changed (the Team was renamed, an Owner's email
/// or name changed, an Owner stopped being one). The billing worker updates the customer, but only while Stripe still
/// has <see cref="From"/>, the value that changed: a name or email the customer set themselves (in Checkout or the
/// customer portal) stays. Added in the same transaction as the change; a workspace can have several, handled in order.
/// </summary>
public sealed class BillingCustomerUpdate
{
    public const int ValueMaxLength = 320;

    private BillingCustomerUpdate()
    {
    }

    public long Id { get; private set; }

    public string WorkspaceId { get; private set; } = string.Empty;

    public BillingCustomerField Field { get; private set; }

    /// <summary>The value before the change, as the customer would still have it.</summary>
    public string From { get; private set; } = string.Empty;

    /// <summary>The person the change is about (whose email or name it was), when there is one.</summary>
    public string? AccountId { get; private set; }

    public DateTime EnqueuedAt { get; private set; }

    public DateTime NextAttemptAt { get; private set; }

    public int Attempts { get; private set; }

    public string? LastError { get; private set; }

    public static BillingCustomerUpdate For(
        string workspaceId, BillingCustomerField field, string from, string? accountId, DateTime now) =>
        new()
        {
            WorkspaceId = workspaceId,
            Field = field,
            From = from.Length > ValueMaxLength ? from[..ValueMaxLength] : from,
            AccountId = accountId,
            EnqueuedAt = now,
            NextAttemptAt = now
        };

    public void RecordFailure(string error, DateTime nextAttemptAt)
    {
        Attempts++;
        LastError = StoredText.Clip(error, 500);
        NextAttemptAt = nextAttemptAt;
    }
}
