using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Accounts.Tests.TestSupport;

/// <summary>Real signed JWTs for the in-memory API, so the bearer schemes, audiences and roles are exercised.</summary>
public static class TestTokens
{
    public const string Issuer = "https://idp.test/realms/jagveer";
    public const string AccountCenterClient = "account-center";
    public const string ServiceAudience = "accounts-api";

    public static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("test-signing-key-for-accounts-api-tests-0123456789")) { KeyId = "test" };

    private static readonly JsonWebTokenHandler Handler = new();

    /// <summary>A user's access token for the account center, as Keycloak issues it.</summary>
    /// <param name="type">The <c>typ</c> claim: <c>Bearer</c> for access tokens, <c>ID</c> for ID tokens; null leaves it out.</param>
    /// <param name="authorizedParty">The <c>azp</c> claim: the client the token was issued to.</param>
    public static string User(
        string sub, string email, bool emailVerified = true, string? name = null, string? username = null,
        string audience = AccountCenterClient, DateTimeOffset? authTime = null, string? type = "Bearer",
        string authorizedParty = AccountCenterClient)
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = sub,
            ["azp"] = authorizedParty,
            ["email"] = email,
            ["email_verified"] = emailVerified,
            ["name"] = name ?? email.Split('@')[0],
            ["preferred_username"] = username ?? email
        };
        if (authTime is { } signedIn)
            claims["auth_time"] = signedIn.ToUnixTimeSeconds();
        if (type is not null)
            claims["typ"] = type;
        return Create(audience, claims);
    }

    /// <summary>A product service client's access token (client credentials grant).</summary>
    public static string Service(string clientId, string audience = ServiceAudience, string? type = "Bearer",
        DateTime? expires = null)
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = $"service-account-{clientId}",
            ["azp"] = clientId
        };
        if (type is not null)
            claims["typ"] = type;
        return Create(audience, claims, expires);
    }

    private static string Create(string audience, Dictionary<string, object> claims, DateTime? expires = null) =>
        Handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            Claims = claims,
            IssuedAt = DateTime.UtcNow,
            NotBefore = DateTime.UtcNow.AddMinutes(-5),
            Expires = expires ?? DateTime.UtcNow.AddMinutes(30),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256)
        });
}
