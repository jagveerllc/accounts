namespace Accounts.Domain.Usage;

/// <summary>
/// What a deleted account had used of the month's free included usage, by a hash of its email address, so that signing up
/// again with the address doesn't start the month's allowance over. Kept until the month ends, and only where the
/// operator turned it on (<c>Usage:RememberDeletedAccounts</c>).
/// </summary>
public sealed class DeletedAccountUsage
{
    public const int HashLength = 64;

    private DeletedAccountUsage()
    {
    }

    /// <summary>Purpose-specific keyed digest of the normalized address.</summary>
    public string AddressHash { get; private set; } = string.Empty;

    public long UsedMicros { get; private set; }

    /// <summary>The end of the calendar month (UTC): Free's allowance starts over then.</summary>
    public DateTime ExpiresAt { get; private set; }

    public static DeletedAccountUsage Create(string addressHash, long usedMicros, DateTime expiresAt) =>
        new() { AddressHash = addressHash, UsedMicros = usedMicros, ExpiresAt = expiresAt };

    /// <summary>Another account with the address was deleted. In the same month, the amount never goes down.</summary>
    public void Remember(long usedMicros, DateTime expiresAt)
    {
        UsedMicros = ExpiresAt == expiresAt ? Math.Max(UsedMicros, usedMicros) : usedMicros;
        ExpiresAt = expiresAt;
    }
}
