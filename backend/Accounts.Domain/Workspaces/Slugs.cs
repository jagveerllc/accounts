using System.Text;
using System.Text.RegularExpressions;

namespace Accounts.Domain.Workspaces;

/// <summary>
/// What a workspace's address, and so a handle (saas-design.md 12.19), looks like: lowercase <c>[a-z0-9-]</c>, 3 to 40
/// characters, not starting or ending with a hyphen. Words that apps use in URLs, or that sound like the people who run the
/// installation, are reserved.
/// </summary>
public static partial class Slugs
{
    public const int MinLength = 3;
    public const int MaxLength = 40;

    public const string Rules =
        "Handles are 3 to 40 lowercase letters, digits and hyphens, and don't start or end with a hyphen.";

    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "abuse", "account", "accounts", "admin", "administrator", "anonymous", "api", "app", "apps", "assets", "auth", "billing",
        "contact", "deleted", "everyone", "help", "info", "invitations", "legal", "login", "logout", "me", "members", "moderation",
        "moderator", "moderators", "new", "null", "official", "personal", "privacy", "profile", "profiles", "root", "security",
        "settings", "signin", "signout", "staff", "static", "support", "system", "team", "teams", "terms", "undefined", "usage",
        "welcome", "workspace", "workspaces", "www"
    };

    public static bool IsValid(string? slug) =>
        slug is { Length: >= MinLength and <= MaxLength } && Pattern().IsMatch(slug);

    public static bool IsReserved(string slug) => Reserved.Contains(slug);

    /// <summary>
    /// Turns free text (a name, a username, an email's local part) into slug characters: lowercase, other
    /// characters replaced by hyphens, runs of hyphens collapsed, trimmed to <see cref="MaxLength"/>. The result
    /// can be shorter than <see cref="MinLength"/> or empty.
    /// </summary>
    public static string FromText(string? text)
    {
        var builder = new StringBuilder();
        foreach (var c in (text ?? string.Empty).Normalize(NormalizationForm.FormD).ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
                builder.Append(c);
            else if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark)
                continue; // é -> e
            else if (builder.Length > 0 && builder[^1] != '-')
                builder.Append('-');
        }

        var slug = builder.ToString().Trim('-');
        return slug.Length <= MaxLength ? slug : slug[..MaxLength].TrimEnd('-');
    }

    /// <summary>
    /// A valid candidate from free text: <see cref="FromText"/>, padded with <paramref name="fallback"/> when too
    /// short. The candidate may still be reserved or taken.
    /// </summary>
    public static string Suggest(string? text, string fallback)
    {
        var slug = FromText(text);
        if (slug.Length < MinLength)
            slug = FromText(string.IsNullOrEmpty(slug) ? fallback : $"{slug}-{fallback}");
        return slug;
    }

    /// <summary><paramref name="slug"/> with <c>-{suffix}</c>, shortened so the result fits.</summary>
    public static string WithSuffix(string slug, string suffix)
    {
        var room = MaxLength - suffix.Length - 1;
        var stem = slug.Length <= room ? slug : slug[..room].TrimEnd('-');
        return $"{stem}-{suffix}";
    }

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
