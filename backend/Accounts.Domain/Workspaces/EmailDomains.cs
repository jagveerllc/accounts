namespace Accounts.Domain.Workspaces;

/// <summary>
/// Email domains for a Team's allowed email domains (<see cref="AllowedEmailDomain"/>): what an Owner types, the domain
/// of an address, and the public email providers no Team may allow, because anyone can get an address there.
/// </summary>
public static class EmailDomains
{
    public const int MaxLength = 253;

    /// <summary>Providers anyone can sign up with, matched exactly.</summary>
    private static readonly HashSet<string> PublicProviders = new(StringComparer.Ordinal)
    {
        "gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "live.com", "msn.com", "passport.com",
        "windowslive.com", "yahoo.com", "ymail.com", "rocketmail.com", "aol.com", "aim.com", "icloud.com", "me.com",
        "mac.com", "proton.me", "protonmail.com", "protonmail.ch", "pm.me", "tutanota.com", "tutanota.de",
        "tutamail.com", "tuta.io", "tuta.com", "gmx.com", "gmx.net", "gmx.de", "gmx.at", "gmx.ch", "web.de", "mail.com",
        "email.com", "usa.com", "zoho.com", "zohomail.com", "yandex.com", "yandex.ru", "ya.ru", "mail.ru", "inbox.ru",
        "list.ru", "bk.ru", "rambler.ru", "qq.com", "foxmail.com", "163.com", "126.com", "yeah.net", "sina.com",
        "naver.com", "daum.net", "hanmail.net", "fastmail.com", "fastmail.fm", "hey.com", "hushmail.com", "mailbox.org",
        "posteo.de", "posteo.net", "disroot.org", "riseup.net", "duck.com", "startmail.com", "t-online.de",
        "freenet.de", "orange.fr", "wanadoo.fr", "free.fr", "laposte.net", "sfr.fr", "libero.it", "virgilio.it",
        "tiscali.it", "btinternet.com", "sky.com", "comcast.net", "verizon.net", "att.net", "sbcglobal.net",
        "bellsouth.net", "cox.net", "charter.net", "earthlink.net", "rediffmail.com", "seznam.cz", "wp.pl", "o2.pl",
        "interia.pl", "onet.pl", "bigpond.com", "optusnet.com.au", "shaw.ca", "rogers.com", "sympatico.ca",
        "uol.com.br", "bol.com.br", "terra.com.br",
        // Disposable addresses.
        "mailinator.com", "guerrillamail.com", "sharklasers.com", "10minutemail.com", "temp-mail.org", "yopmail.com",
    };

    /// <summary>
    /// Providers with an address domain per country (<c>yahoo.co.uk</c>, <c>hotmail.fr</c>, <c>outlook.com.au</c>):
    /// refused under any top-level domain, with or without a short second level (<c>co</c>, <c>com</c>, <c>ne</c>).
    /// </summary>
    private static readonly HashSet<string> PublicProviderNames = new(StringComparer.Ordinal)
    {
        "gmail", "googlemail", "hotmail", "outlook", "live", "msn", "yahoo", "ymail", "aol", "gmx", "yandex", "icloud",
        "protonmail", "zoho",
    };

    /// <summary>
    /// The domain as stored: lower case, without a leading <c>@</c> or trailing dot. Null when it isn't an ASCII domain
    /// name with at least two labels (letters, digits and hyphens, 1 to 63 characters each, 253 in all) whose last
    /// label isn't a number. Internationalized domains are entered in their <c>xn--</c> form.
    /// </summary>
    public static string? Normalize(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.StartsWith('@'))
            text = text[1..];
        if (text.EndsWith('.'))
            text = text[..^1];
        text = text.ToLowerInvariant();
        if (text.Length is 0 or > MaxLength)
            return null;

        var labels = text.Split('.');
        if (labels.Length < 2)
            return null;
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' ||
                !label.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
                return null;
        }
        return labels[^1].All(char.IsAsciiDigit) ? null : text;
    }

    /// <summary>The normalized domain of an email address, or null when it has none.</summary>
    public static string? Of(string? email)
    {
        var address = email ?? string.Empty;
        var at = address.LastIndexOf('@');
        return at < 1 ? null : Normalize(address[(at + 1)..]);
    }

    /// <summary>True for a public email provider's domain (normalized), which no Team may allow.</summary>
    public static bool IsPublicProvider(string domain)
    {
        if (PublicProviders.Contains(domain))
            return true;
        var labels = domain.Split('.');
        return PublicProviderNames.Contains(labels[0]) &&
               (labels.Length == 2 || labels.Length == 3 && labels[1].Length <= 3);
    }
}

/// <summary>
/// An email domain a Team allows (saas-design.md 12.4, "Joining a Team"): anyone signed in with a verified email on it
/// can find the Team under "Teams you can join" and join it as a Member, within its member and seat limits. Only an
/// Owner whose own verified email is on the domain adds it (<see cref="Workspace.AllowEmailDomain"/>).
/// </summary>
public sealed class AllowedEmailDomain
{
    /// <summary>How many domains one Team may allow.</summary>
    public const int MaxPerWorkspace = 10;

    private AllowedEmailDomain()
    {
    }

    internal AllowedEmailDomain(string workspaceId, string domain, string addedByAccountId, DateTime now)
    {
        WorkspaceId = workspaceId;
        Domain = domain;
        AddedByAccountId = addedByAccountId;
        CreatedAt = now;
    }

    public string WorkspaceId { get; private set; } = string.Empty;

    /// <summary>Normalized (<see cref="EmailDomains.Normalize"/>).</summary>
    public string Domain { get; private set; } = string.Empty;

    public string AddedByAccountId { get; private set; } = string.Empty;

    public DateTime CreatedAt { get; private set; }
}
