using Microsoft.Extensions.Options;

namespace Accounts.Application.Common;

/// <summary>Deployment environment, as the app itself understands it (separate from ASPNETCORE_ENVIRONMENT).</summary>
public enum AppEnvironment
{
    Production,
    Staging,
    Development
}

/// <summary>Settings from the <c>App</c> configuration section.</summary>
public sealed class AppOptions
{
    public const string SectionName = "App";

    /// <summary>
    /// The URL users reach the account center on, for example <c>https://account.jagveer.com</c>. Used for
    /// invitation links, the <c>links</c> in usage-limit problems, and as the default CORS origin.
    /// </summary>
    public string PublicUrl { get; set; } = "http://localhost:8080";

    /// <summary><c>Development</c> turns on development-only endpoints (credit grants). Default <c>Production</c>.</summary>
    public AppEnvironment Environment { get; set; } = AppEnvironment.Production;

    /// <summary>
    /// Origins the account center may send users back to with <c>?return=</c> (for example
    /// <c>https://app.chaox.io</c>). Anything else is ignored, so there are no open redirects.
    /// Not initialised here because the configuration binder appends to existing list items.
    /// </summary>
    public List<string>? ReturnUrlOrigins { get; set; }

    /// <summary>
    /// Each product's app and website in this environment, by catalog product key
    /// (<c>App:ProductLinks:chaox:AppUrl</c>, <c>App:ProductLinks:chaox:SiteUrl</c>). The Apps menu links the apps,
    /// and the workspace overview both. A product without them gets no link; keys that aren't catalog products are
    /// ignored.
    /// </summary>
    public Dictionary<string, ProductLinkOptions> ProductLinks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsDevelopment => Environment == AppEnvironment.Development;

    public string BuildUrl(string relativePath) => $"{PublicUrl.TrimEnd('/')}/{relativePath.TrimStart('/')}";

    /// <summary>True for an absolute link into the product's app (<see cref="ProductLinks"/>): the same scheme, host and port.</summary>
    public bool IsAppLink(string product, string? link) =>
        ProductLinks.TryGetValue(product, out var links) && Origin(Link(links.AppUrl)) is { } app &&
        IsValidPublicUrl(link) && string.Equals(Origin(link), app, StringComparison.OrdinalIgnoreCase);

    private static string? Origin(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : null;

    /// <summary>True for http(s) URLs on localhost, 127.0.0.1 or ::1.</summary>
    public static bool IsLocalUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host == "127.0.0.1" || uri.Host == "[::1]");

    public static bool IsValidPublicUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && string.IsNullOrEmpty(uri.UserInfo);

    /// <summary>True for an empty value or an absolute http(s) URL: an optional link.</summary>
    public static bool IsValidOptionalUrl(string? value) => string.IsNullOrWhiteSpace(value) || IsValidPublicUrl(value.Trim());

    /// <summary>The settings that name a link and aren't empty or absolute http(s) URLs.</summary>
    public IReadOnlyList<string> InvalidLinks() =>
        ProductLinks.SelectMany(p => new[]
            {
                ($"{SectionName}:ProductLinks:{p.Key}:AppUrl", p.Value?.AppUrl),
                ($"{SectionName}:ProductLinks:{p.Key}:SiteUrl", p.Value?.SiteUrl),
            })
            .Where(link => !IsValidOptionalUrl(link.Item2))
            .Select(link => link.Item1)
            .ToList();

    /// <summary>A configured link without surrounding space, or null when it is empty.</summary>
    public static string? Link(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>The configured return origins as <c>scheme://host[:port]</c>, without invalid entries.</summary>
    public IReadOnlyList<string> NormalizedReturnUrlOrigins() =>
        (ReturnUrlOrigins ?? [])
            .Select(origin => Uri.TryCreate(origin?.Trim(), UriKind.Absolute, out var uri) &&
                              (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                ? uri.GetLeftPart(UriPartial.Authority)
                : null)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}

/// <summary>One product's links in this environment (<c>App:ProductLinks:&lt;product&gt;</c>).</summary>
public sealed class ProductLinkOptions
{
    /// <summary>The product's app, for example <c>https://app.chaox.io</c>.</summary>
    public string? AppUrl { get; set; }

    /// <summary>The product's website, for example <c>https://chaox.io</c>.</summary>
    public string? SiteUrl { get; set; }
}

/// <summary>Refuses an <c>App:ProductLinks</c> entry that isn't empty or an absolute http(s) URL.</summary>
public sealed class AppLinksValidator : IValidateOptions<AppOptions>
{
    public ValidateOptionsResult Validate(string? name, AppOptions options)
    {
        var invalid = options.InvalidLinks();
        return invalid.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"{string.Join(", ", invalid)} must be empty or an absolute http(s) URL.");
    }
}
