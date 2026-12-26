using System.Text.Json;
using System.Text.RegularExpressions;
using Accounts.Tests.Domain;
using FluentAssertions;

namespace Accounts.Tests.ClaimSync;

/// <summary>
/// The claim sync writes <c>workspaces_{product}</c> for every catalog product. Keycloak drops a user attribute its
/// user profile doesn't declare, so a product in the catalog without its attribute in the realm is never stored:
/// the writer then finds it missing and rewrites the user on every sync, and the product's tokens never carry the
/// claim. Every catalog product therefore needs, in both realms, the admin-only attribute and (in the production
/// realm) a client whose <c>workspaces</c> mapper reads it.
/// </summary>
public class RealmAttributesTests
{
    private static readonly string Realm = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "realm", "jagveer.yaml"));

    public static TheoryData<string> Products => new(PlanChangeTests.ExampleCatalog().Products.Keys);

    [Theory]
    [MemberData(nameof(Products))]
    public void TheProductionRealm_DeclaresTheAttribute_AndMapsIt(string product)
    {
        var attribute = Regex.Match(Realm,
            $@"^    - name: workspaces_{product}\n(?<body>(?:      .*\n)+)", RegexOptions.Multiline);
        attribute.Success.Should().BeTrue("the user profile must declare workspaces_{0}", product);
        attribute.Groups["body"].Value.Should().Contain("length: { max: 65536 }")
            .And.Contain("permissions: { view: [admin], edit: [admin] }");

        var client = Regex.Match(Realm, $@"^  - clientId: {product}\n(?<body>(?:    .*\n|\n)+?)(?=^  - clientId: |^  #|^# ---)", RegexOptions.Multiline);
        client.Success.Should().BeTrue("the realm needs the {0} client", product);
        client.Groups["body"].Value.Should().Contain($"user.attribute: workspaces_{product}")
            .And.Contain("claim.name: workspaces")
            .And.Contain($"included.client.audience: {product}")
            .And.Contain("fullScopeAllowed: false");
    }

    [Theory]
    [MemberData(nameof(Products))]
    public void TheDevelopmentRealm_DeclaresTheAttribute(string product)
    {
        using var realm = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "realm", "dev-realm.json")));
        var profile = realm.RootElement.GetProperty("components").GetProperty("org.keycloak.userprofile.UserProfileProvider")[0]
            .GetProperty("config").GetProperty("kc.user.profile.config")[0].GetString()!;
        using var attributes = JsonDocument.Parse(profile);

        var attribute = attributes.RootElement.GetProperty("attributes").EnumerateArray()
            .Where(a => a.GetProperty("name").GetString() == $"workspaces_{product}")
            .ToList();
        attribute.Should().ContainSingle("the development realm's user profile must declare workspaces_{0}", product);
        attribute[0].GetProperty("permissions").GetRawText().Should().Be("""{"view":["admin"],"edit":["admin"]}""");
    }

    [Fact]
    public void Caxadia_HasItsActorClaim()
    {
        var client = Regex.Match(Realm, @"^  - clientId: caxadia\n(?<body>(?:    .*\n|\n)+?)(?=^  - clientId: |^  #)", RegexOptions.Multiline)
            .Groups["body"].Value;
        client.Should().Contain("protocolMapper: oidc-hardcoded-claim-mapper").And.Contain("claim.name: caxadia_actor")
            .And.Contain("claim.value: human").And.Contain("login_theme: caxadia");
    }

    [Fact]
    public void NoClient_HasRolesOfItsOwn() => Realm.Should().Contain("\nroles:\n  client: {}\n");
}
