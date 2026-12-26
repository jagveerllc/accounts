using Accounts.Domain.Common;
using Jagveer.Platform.Contracts.Formats;

namespace Accounts.Domain.Accounts;

/// <summary>
/// A person's login: one Keycloak user, shared by every product. Keyed by the token's <c>sub</c>, which in
/// Keycloak is the user ID, so the claim sync writes to <c>/users/{Sub}</c>.
/// </summary>
public sealed class Account
{
    public const int EmailMaxLength = 254;
    public const int NameMaxLength = 255;
    public const int UsernameMaxLength = 255;
    public const int SubMaxLength = 255;

    private Account()
    {
    }

    public string Id { get; private set; } = string.Empty;

    /// <summary>The identity provider's subject (Keycloak user ID).</summary>
    public string Sub { get; private set; } = string.Empty;

    public string Email { get; private set; } = string.Empty;

    /// <summary><see cref="Email"/> in lowercase, for case-insensitive matching.</summary>
    public string EmailNormalized { get; private set; } = string.Empty;

    public bool EmailVerified { get; private set; }

    public string Name { get; private set; } = string.Empty;

    /// <summary><c>preferred_username</c>, when the provider sends one.</summary>
    public string? Username { get; private set; }

    public DateTime CreatedAt { get; private set; }

    public DateTime LastSeenAt { get; private set; }

    /// <summary>
    /// The latest sign-in or registration the identity provider recorded (in any product), from its event log; null
    /// until one is seen.
    /// </summary>
    public DateTime? LastSignInAt { get; private set; }

    /// <summary>The later of <see cref="LastSignInAt"/> and <see cref="LastSeenAt"/>: when the person was last active.</summary>
    public DateTime LastActiveAt => LastSignInAt is { } signIn && signIn > LastSeenAt ? signIn : LastSeenAt;

    /// <summary>When the <c>workspaces</c> claim was last written to the identity provider.</summary>
    public DateTime? ClaimSyncedAt { get; private set; }

    /// <summary>When the last claim sync attempt finished, successful or not.</summary>
    public DateTime? ClaimSyncAttemptedAt { get; private set; }

    /// <summary>The last claim sync error, or null when the last attempt succeeded.</summary>
    public string? ClaimSyncError { get; private set; }

    /// <summary>
    /// When the person deleted the account. The row stays as a tombstone with its ID and subject only (usage records
    /// and the deletion feed refer to it), so the subject can never be provisioned again.
    /// </summary>
    public DateTime? DeletedAt { get; private set; }

    public bool IsDeleted => DeletedAt.HasValue;

    /// <summary>What a deleted account is called wherever its ID is still shown (a Team's usage by member).</summary>
    public const string DeletedName = "Deleted account";

    public static Account Create(string sub, string? email, bool emailVerified, string? name, string? username, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(sub) || sub.Contains('\0'))
            throw new ArgumentException("An account needs a subject.", nameof(sub));
        if (sub.Length > SubMaxLength)
            throw new ArgumentException($"A subject is at most {SubMaxLength} characters.", nameof(sub));

        var account = new Account
        {
            Id = Ids.New(Ids.Account, now),
            Sub = sub,
            CreatedAt = now,
            LastSeenAt = now
        };
        account.SyncProfile(email, emailVerified, name, username);
        return account;
    }

    public static string NormalizeEmail(string? email) => (email ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>
    /// Copies the profile from the identity provider. Values longer than the columns are truncated, never
    /// refused: the identity provider decides what a valid profile is, and one odd profile must not lock a person
    /// out (or stall provisioning for everyone). A truncated email is no longer the address the provider verified,
    /// so it is stored as unverified and can never match an invitation. Returns true when anything changed.
    /// </summary>
    public bool SyncProfile(string? email, bool emailVerified, string? name, string? username)
    {
        var trimmedEmail = (email ?? string.Empty).Trim();
        var newEmail = Truncate(trimmedEmail, EmailMaxLength);
        if (newEmail != trimmedEmail)
            emailVerified = false;
        var newUsername = string.IsNullOrWhiteSpace(username) ? null : Truncate(username.Trim(), UsernameMaxLength);
        // A name with something in it that can't be seen could pass for another person's, in emails and lists of members.
        var newName = Truncate(ShownText.Clean(Truncate(name ?? string.Empty, NameMaxLength), NameMaxLength) ?? newUsername ?? newEmail, NameMaxLength);

        var changed = Email != newEmail || EmailVerified != emailVerified || Name != newName || Username != newUsername;
        Email = newEmail;
        EmailNormalized = NormalizeEmail(newEmail);
        EmailVerified = emailVerified;
        Name = newName;
        Username = newUsername;
        return changed;
    }

    /// <summary>True when the identity provider has verified the email and it equals <paramref name="email"/>, ignoring case.</summary>
    public bool HasVerifiedEmail(string email) =>
        EmailVerified && EmailNormalized.Length > 0 && EmailNormalized == NormalizeEmail(email);

    public void MarkSeen(DateTime now) => LastSeenAt = now;

    /// <summary>Records a sign-in from the identity provider's events; older or repeated events change nothing.</summary>
    /// <returns>True when it was newer than the one recorded.</returns>
    public bool RecordSignIn(DateTime at)
    {
        if (IsDeleted || LastSignInAt >= at)
            return false;
        LastSignInAt = at;
        return true;
    }

    private static string Truncate(string value, int maxLength) =>
        StoredText.Clip(value, maxLength).TrimEnd();

    /// <summary>
    /// Deletes the account: clears the profile (email, name, username) and keeps the ID and subject. The caller has
    /// already deleted or left the account's workspaces.
    /// </summary>
    public void MarkDeleted(DateTime now)
    {
        if (IsDeleted)
            return;
        DeletedAt = now;
        Email = string.Empty;
        EmailNormalized = string.Empty;
        EmailVerified = false;
        Name = DeletedName;
        Username = null;
        LastSignInAt = null;
        ClaimSyncError = null;
    }

    public void RecordClaimSync(DateTime now, string? error)
    {
        ClaimSyncAttemptedAt = now;
        ClaimSyncError = error is null ? null : StoredText.Clip(error, 2000);
        if (error is null)
            ClaimSyncedAt = now;
    }
}
