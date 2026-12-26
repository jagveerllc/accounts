using Accounts.Domain.Common;

namespace Accounts.Domain.Usage;

/// <summary>
/// An audit row for credit added to a workspace: a purchase (a credit pack's Checkout Session, in
/// <see cref="SourceReference"/>, which is unique so a purchase is credited once) or a development grant.
/// </summary>
public sealed class CreditGrant
{
    private CreditGrant()
    {
    }

    public string Id { get; private set; } = string.Empty;

    public string WorkspaceId { get; private set; } = string.Empty;

    public long AmountMicros { get; private set; }

    public string Reason { get; private set; } = string.Empty;

    public string? GrantedByAccountId { get; private set; }

    /// <summary>What paid for it, for example a Stripe Checkout Session ID. Unique when set.</summary>
    public string? SourceReference { get; private set; }

    public DateTime CreatedAt { get; private set; }

    public static CreditGrant Create(
        string workspaceId, long amountMicros, string reason, string? grantedBy, DateTime now, string? sourceReference = null) =>
        new()
        {
            SourceReference = sourceReference,
            Id = Ids.New(Ids.CreditGrant, now),
            WorkspaceId = workspaceId,
            AmountMicros = amountMicros,
            Reason = reason,
            GrantedByAccountId = grantedBy,
            CreatedAt = now
        };
}
