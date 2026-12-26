using Accounts.Domain.Common;
using Jagveer.Platform.Contracts.Accounts;

namespace Accounts.Domain.Accounts;

/// <summary>
/// One thing a person decided for themselves in an app, such as the theme (saas-design.md 12.20). Three are the same in every
/// app (<see cref="PersonSettings.IsShared"/>); of the others, each app sees only its own. The value is JSON that only the app
/// understands. Without a row, the app's own default applies.
/// </summary>
public sealed class AccountSetting
{
    private AccountSetting()
    {
    }

    /// <summary>The <see cref="Product"/> of a setting that every app shares.</summary>
    public const string EveryApp = "";

    /// <summary>How many one app can keep for a person: far more than a settings page has, and a bound on what is stored.</summary>
    public const int MaxPerProduct = 100;

    public string AccountId { get; private set; } = string.Empty;

    public string Product { get; private set; } = EveryApp;

    public string Key { get; private set; } = string.Empty;

    public string Value { get; private set; } = string.Empty;

    public DateTime UpdatedAt { get; private set; }

    public static AccountSetting Create(string accountId, string product, string key, string value, DateTime now) =>
        new() { AccountId = accountId, Product = product, Key = key, Value = value, UpdatedAt = now };

    public void Set(string value, DateTime now)
    {
        Value = value;
        UpdatedAt = now;
    }

    public static DomainException TooMany() => DomainException.Conflict("too-many-settings",
        $"An app can keep {MaxPerProduct} settings for a person.");
}
