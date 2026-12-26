using Accounts.Domain.Common;

namespace Accounts.Domain.Accounts;

/// <summary>
/// A deleted account: one entry of the account-deletion feed (<c>GET /v1/account-deletions</c>), which the products
/// read to erase the person's data, and the outbox row for deleting the user at the identity provider.
/// <see cref="Id"/> is the feed cursor: assigned on save, in commit order (<c>AccountsDbContext</c>).
/// </summary>
public sealed class AccountDeletion : IFeedEvent
{
    public const int ErrorMaxLength = 2000;

    private AccountDeletion()
    {
    }

    public long Id { get; private set; }

    public string AccountId { get; private set; } = string.Empty;

    /// <summary>The identity provider's subject: the key every product knows the person by.</summary>
    public string Sub { get; private set; } = string.Empty;

    public DateTime DeletedAt { get; private set; }

    /// <summary>When the identity provider's user was deleted (or found gone). Null while that is still to do.</summary>
    public DateTime? IdentityDeletedAt { get; private set; }

    public int IdentityAttempts { get; private set; }

    /// <summary>When the identity provider deletion is tried (again).</summary>
    public DateTime IdentityNextAttemptAt { get; private set; }

    public string? IdentityError { get; private set; }

    public static AccountDeletion For(Account account, DateTime now) => new()
    {
        AccountId = account.Id,
        Sub = account.Sub,
        DeletedAt = now,
        IdentityNextAttemptAt = now
    };

    public void AssignId(long id) => Id = id;

    public void IdentityDeleted(DateTime now)
    {
        IdentityDeletedAt = now;
        IdentityError = null;
    }

    public void IdentityDeletionFailed(string error, DateTime nextAttemptAt)
    {
        IdentityAttempts++;
        IdentityError = StoredText.Clip(error, ErrorMaxLength);
        IdentityNextAttemptAt = nextAttemptAt;
    }
}
