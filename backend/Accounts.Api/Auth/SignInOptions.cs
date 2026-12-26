using Microsoft.Extensions.Options;

namespace Accounts.Api.Auth;

/// <summary>
/// The <c>Accounts</c> section, with the names it has in every app: who signs people in. <c>GET /api/config</c> returns the
/// public parts, so nothing here may be a secret.
/// </summary>
public sealed class SignInOptions
{
    public const string SectionName = "Accounts";

    /// <summary>The account center's public PKCE client, also the audience of its access tokens.</summary>
    public const string ClientId = "account-center";

    /// <summary>The Keycloak realm as people's browsers reach it, for example <c>https://login.jagveer.com/realms/jagveer</c>.</summary>
    public string Issuer { get; set; } = "";

    /// <summary>Where the API reads the issuer's metadata when it can't use the issuer's own address (compose).</summary>
    public string? MetadataAddress { get; set; }

    /// <summary>The realm has an external sign-in provider, so the account center shows Linked accounts.</summary>
    public bool LinkedAccounts { get; set; }

    /// <summary>An issuer on this computer, for development and tests. Only then http is accepted.</summary>
    internal bool IsLocal => Uri.TryCreate(Issuer, UriKind.Absolute, out var url) &&
        (url.IsLoopback || url.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase));
}

public sealed class SignInOptionsValidator : IValidateOptions<SignInOptions>
{
    public ValidateOptionsResult Validate(string? name, SignInOptions options)
    {
        var failures = new List<string>();
        var scheme = options.IsLocal ? "an http or https" : "an https";
        if (!IsUrl(options.Issuer, options.IsLocal))
            failures.Add($"Accounts:Issuer must be {scheme} URL (the Keycloak realm).");
        if (!string.IsNullOrWhiteSpace(options.MetadataAddress) && !IsUrl(options.MetadataAddress, options.IsLocal))
            failures.Add($"Accounts:MetadataAddress must be {scheme} URL.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static bool IsUrl(string value, bool http) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url) && url is { UserInfo: "", Fragment: "" } &&
        (url.Scheme == Uri.UriSchemeHttps || http && url.Scheme == Uri.UriSchemeHttp);
}
