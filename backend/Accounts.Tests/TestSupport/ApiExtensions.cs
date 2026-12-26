using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Accounts.Application.Workspaces;
using Accounts.Domain.Workspaces;
using Accounts.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.TestSupport;

/// <summary>Short helpers for API tests. Responses are read as <see cref="JsonElement"/>.</summary>
public static class ApiExtensions
{
    public static async Task<JsonElement> GetJsonAsync(this HttpClient client, string url, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await client.GetAsync(url);
        return await ReadAsync(response, expected);
    }

    public static async Task<JsonElement> PostJsonAsync(this HttpClient client, string url, object? body, HttpStatusCode expected)
    {
        var response = body is null ? await client.PostAsync(url, null) : await client.PostAsJsonAsync(url, body);
        return await ReadAsync(response, expected);
    }

    /// <summary>
    /// Usage as an app reports it: a hold (here of 1), then what was really used, which may be more than the pool has.
    /// </summary>
    public static async Task<JsonElement> UseAsync(this HttpClient app, object usage)
    {
        var body = JsonSerializer.SerializeToNode(usage)!.AsObject();
        var actual = new { quantity = body["quantity"]!.GetValue<decimal>() };
        body["quantity"] = 1;
        var hold = await app.PostJsonAsync("/v1/usage/reservations", body, HttpStatusCode.Created);
        return await app.PostJsonAsync($"/v1/usage/reservations/{hold.Str("reservationId")}/commit", actual, HttpStatusCode.OK);
    }

    /// <summary>Confirm the exact plan returned by a fresh preview.</summary>
    public static async Task<JsonElement> ConfirmPlanAsync(this HttpClient client, string url, object plan, HttpStatusCode expected)
    {
        var preview = await client.PostJsonAsync(url + "/preview", plan, HttpStatusCode.OK);
        var body = JsonSerializer.SerializeToNode(plan)!.AsObject();
        body["previewRevision"] = preview.Str("previewRevision");
        return await client.PostJsonAsync(url, body, expected);
    }

    public static async Task<JsonElement> PatchJsonAsync(this HttpClient client, string url, object body, HttpStatusCode expected)
    {
        var response = await client.PatchAsJsonAsync(url, body);
        return await ReadAsync(response, expected);
    }

    public static async Task<JsonElement> PutJsonAsync(this HttpClient client, string url, object body, HttpStatusCode expected)
    {
        var response = await client.PutAsJsonAsync(url, body);
        return await ReadAsync(response, expected);
    }

    public static async Task<JsonElement> DeleteAsync(this HttpClient client, string url, HttpStatusCode expected)
    {
        var response = await client.DeleteAsync(url);
        return await ReadAsync(response, expected);
    }

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri} returned {body}");
        return string.IsNullOrWhiteSpace(body) ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    public static string Str(this JsonElement element, string property) => element.GetProperty(property).GetString()!;

    /// <summary>The <c>code</c> of a problem details response.</summary>
    public static string Code(this JsonElement problem) => problem.GetProperty("code").GetString()!;
}

/// <summary>A signed-in test user with its own client.</summary>
public sealed class TestUser
{
    public TestUser(AccountsApiFactory factory, string name, string? email = null, bool emailVerified = true, string? username = null)
    {
        Name = name;
        Email = email ?? $"{name.ToLowerInvariant()}@example.com";
        Sub = $"sub-{(name.Length > 40 ? name[..40] : name).ToLowerInvariant()}";
        _factory = factory;
        _emailVerified = emailVerified;
        _username = username ?? name.ToLowerInvariant();
        // Signed in "now" on the test clock, as a fresh Keycloak sign-in would be (auth_time).
        Client = SignedInAt(factory.Time.GetUtcNow());
    }

    private readonly AccountsApiFactory _factory;
    private readonly bool _emailVerified;
    private readonly string _username;

    /// <summary>A client for this user with a token whose sign-in (<c>auth_time</c>) was at <paramref name="authTime"/>, or has none.</summary>
    public HttpClient SignedInAt(DateTimeOffset? authTime) =>
        _factory.ClientFor(TestTokens.User(Sub, Email, _emailVerified, Name, _username, authTime: authTime));

    public string Name { get; }

    public string Email { get; }

    public string Sub { get; }

    public HttpClient Client { get; }

    public async Task<JsonElement> MeAsync() => await Client.GetJsonAsync("/api/me");

    public async Task<string> AccountIdAsync() => (await MeAsync()).Str("id");

    public async Task<JsonElement> CreateTeamAsync(string name, string? slug = null) =>
        await Client.PostJsonAsync("/api/workspaces", new { name, slug }, HttpStatusCode.Created);

    /// <summary>Gives them teams <c>old-1</c> and so on, made too long ago to count as new ones.</summary>
    public async Task HasOldTeamsAsync(int count)
    {
        var id = await AccountIdAsync();
        await _factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var account = await db.Accounts.SingleAsync(a => a.Id == id);
            var then = _factory.Time.GetUtcNow().UtcDateTime - 2 * WorkspaceAllowance.TeamsPeriod;
            for (var i = 1; i <= count; i++)
                db.Workspaces.Add(Workspace.CreateTeam(account, $"Old {i:00}", $"old-{i}", then));
            return await db.SaveChangesAsync();
        });
    }

    public async Task<string> PersonalIdAsync() =>
        (await MeAsync()).GetProperty("workspaces").EnumerateArray().First(w => w.Str("kind") == "personal").Str("id");

    public async Task<JsonElement> ChangeHandleAsync(string profileId, string handle, HttpStatusCode expected = HttpStatusCode.OK) =>
        await Client.PutJsonAsync($"/api/profiles/{profileId}/handle", new { handle }, expected);

    /// <summary>Picks a handle, by default the name, and gives the profile's ID.</summary>
    public async Task<string> WithHandleAsync(string? handle = null)
    {
        var id = await PersonalIdAsync();
        await ChangeHandleAsync(id, handle ?? Name.ToLowerInvariant());
        return id;
    }

    public async Task<JsonElement> InviteAsync(string workspace, string email, string role = "member",
        HttpStatusCode expected = HttpStatusCode.Created) =>
        await Client.PostJsonAsync($"/api/workspaces/{workspace}/invitations", new { email, role }, expected);

    public async Task<JsonElement> AcceptAsync(string acceptUrl, HttpStatusCode expected = HttpStatusCode.OK) =>
        await Client.PostJsonAsync("/api/invitations/accept", new { token = TokenFrom(acceptUrl) }, expected);

    public static string TokenFrom(string acceptUrl) =>
        Uri.UnescapeDataString(new Uri(acceptUrl).Query.TrimStart('?').Split('&')
            .Select(p => p.Split('=', 2)).First(p => p[0] == "token")[1]);

    /// <summary>Invites <paramref name="other"/> to <paramref name="workspace"/> and has them accept.</summary>
    public async Task AddMemberAsync(string workspace, TestUser other, string role = "member")
    {
        var invitation = await InviteAsync(workspace, other.Email, role);
        await other.AcceptAsync(invitation.Str("acceptUrl"));
    }
}
