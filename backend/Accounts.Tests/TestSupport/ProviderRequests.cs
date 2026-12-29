using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Accounts.Application.Administration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Accounts.Tests.TestSupport;

internal sealed class ProviderRequests(HttpClient client)
{
    private const string Root = "/internal/administration/v1";
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    public string? Pin { get; set; }

    public static Dictionary<string, string?> Settings(params AdministrationGrant[] grants)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Administration:Enabled"] = "true", ["Administration:SigningKey"] = Convert.ToBase64String(Key)
        };
        for (var i = 0; i < grants.Length; i++)
        {
            settings[$"Administration:Grants:{i}:Subject"] = grants[i].Subject;
            for (var j = 0; j < grants[i].Permissions.Length; j++)
                settings[$"Administration:Grants:{i}:Permissions:{j}"] = grants[i].Permissions[j];
            for (var j = 0; j < grants[i].MemberInstances.Length; j++)
                settings[$"Administration:Grants:{i}:MemberInstances:{j}"] = grants[i].MemberInstances[j];
            for (var j = 0; j < grants[i].GrantInstances.Length; j++)
                settings[$"Administration:Grants:{i}:GrantInstances:{j}"] = grants[i].GrantInstances[j];
        }
        return settings;
    }

    public async Task<string> ManifestAsync(string actor)
    {
        var response = await SendAsync(actor, "manifest");
        response.EnsureSuccessStatusCode();
        Pin = Hash(await response.Content.ReadAsByteArrayAsync());
        return await response.Content.ReadAsStringAsync();
    }

    public async Task<AdminPage> ListAsync(string actor, string resource, string? query = null)
    {
        var response = await SendAsync(actor, resource + ".read", query: query);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AdminPage>())!;
    }

    public Task<HttpResponseMessage> SendAsync(string actor, string permission, AdminChange? command = null,
        string? query = null, string? signedCapability = null, bool alterBody = false)
    {
        var parts = permission.Split('.');
        var path = permission == "manifest" ? "/manifest" : "/resources/" + parts[0] +
            (command == null ? "" : "/actions/" + parts[1]);
        if (query != null) path += "?q=" + Uri.EscapeDataString(query);
        var request = new HttpRequestMessage(command == null ? HttpMethod.Get : HttpMethod.Post, Root + path);
        var claims = new Dictionary<string, object>
        {
            ["azp"] = "administration", ["sub"] = actor, ["jti"] = Guid.NewGuid().ToString("D"),
            ["instance"] = "accounts", ["capability"] = signedCapability ?? permission
        };
        if (Pin != null) claims["manifest_sha256"] = Pin;
        if (command != null)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(command, JsonSerializerOptions.Web);
            claims["request_id"] = command.RequestId.ToString("D");
            claims["body_sha256"] = Hash(body);
            request.Content = new ByteArrayContent(alterBody ? [.. body, 32] : body);
            request.Content.Headers.ContentType = new("application/json");
        }
        var now = DateTime.UtcNow;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new JsonWebTokenHandler()
            .CreateToken(new SecurityTokenDescriptor
            {
                Issuer = "administration", Audience = "administration:accounts", Claims = claims,
                IssuedAt = now, NotBefore = now, Expires = now.AddSeconds(45),
                SigningCredentials = new(new SymmetricSecurityKey(Key), SecurityAlgorithms.HmacSha256)
            }));
        return client.SendAsync(request);
    }
}
