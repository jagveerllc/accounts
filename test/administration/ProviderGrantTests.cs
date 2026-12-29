using System.Security.Cryptography;
using Accounts.Application.Administration;
using Accounts.Tests.TestSupport;
using Administration.Application;
using Administration.Domain;
using Administration.Infrastructure;
using Xunit;

namespace Accounts.AdministrationInterop;

public sealed class ProviderGrantTests
{
    private sealed class InProcess(AccountsApiFactory accounts) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(ProviderClient.ClientName, name);
            return accounts.CreateClient();
        }
    }

    [Fact]
    public async Task Console_permissions_limit_an_Accounts_approver_even_when_the_provider_grants_more()
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var settings = new Dictionary<string, string?>
        {
            ["Administration:Enabled"] = "true", ["Administration:ManageIdentity"] = "true",
            ["Administration:SigningKey"] = key
        };
        var roles = new[] { "clerk", "limited", "lead" };
        for (var i = 0; i < roles.Length; i++)
        {
            var prefix = $"Administration:Grants:{i}:";
            settings[prefix + "Subject"] = "sub-" + roles[i];
            settings[prefix + "Permissions:0"] = "profiles.read";
            settings[prefix + "Permissions:1"] = "profiles.hide";
            settings[prefix + "Permissions:2"] = "profiles.approve";
        }
        await using var database = string.IsNullOrWhiteSpace(PostgresFactAttribute.ServerConnectionString)
            ? null : TemporaryDatabase.Create();
        await using var accounts = new AccountsApiFactory(settings, postgresConnectionString: database?.ConnectionString);
        foreach (var role in roles) await new TestUser(accounts, role).MeAsync();
        var profile = await new TestUser(accounts, "owner").PersonalIdAsync();
        var provider = new Provider
        {
            Id = "accounts", Origin = "https://accounts.example.test", SigningKey = key,
            ManifestSha256 = ManifestReader.Digest(AdministrationManifest.Encode("accounts",
                [IdentityResource.Definition, InvitationResource.Definition])),
            Grants =
            [
                new() { Subject = "sub-clerk", Permissions = ["profiles.read", "profiles.hide"] },
                new() { Subject = "sub-limited", Permissions = ["profiles.read", "profiles.approve"] },
                new() { Subject = "sub-lead", Permissions = ["profiles.read", "profiles.approve", "profiles.hide"] }
            ]
        };
        var client = new ProviderClient(new InProcess(accounts), TimeProvider.System);
        await client.Discover(provider, "sub-clerk", default);
        async Task<Item> Find(string subject, string id) =>
            (await client.List(provider, subject, "profiles", profile, null, null, default)).Items.Single(i => i.Id == id);
        static Change Review(Item item) => new(item.Id, item.Revision, "Verified", Guid.NewGuid());
        var request = Review(await Find("sub-clerk", profile));
        await client.Change(provider, "sub-clerk", "profiles", "hide", request, default);
        var id = request.RequestId.ToString("N");
        var limited = await Find("sub-limited", id);
        Assert.DoesNotContain("approve", limited.Actions);
        var denied = await Assert.ThrowsAsync<Rejection>(() =>
            client.Change(provider, "sub-limited", "profiles", "approve", Review(limited), default));
        Assert.Equal(403, denied.Status);
        var lead = await Find("sub-lead", id);
        Assert.Contains("approve", lead.Actions);
        await client.Change(provider, "sub-lead", "profiles", "approve", Review(lead), default);
        Assert.Equal("Accounts hold", (await Find("sub-clerk", profile)).Values["state"]);
    }
}
