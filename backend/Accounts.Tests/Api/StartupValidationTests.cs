using System.Net;
using Accounts.Application.Administration;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Options;

namespace Accounts.Tests.Api;

public class StartupValidationTests
{
    private static Exception? StartError(Dictionary<string, string?> settings)
    {
        using var factory = new AccountsApiFactory(settings);
        try
        {
            factory.CreateClient();
            return null;
        }
        catch (AggregateException all)
        {
            return all.InnerExceptions[0]; // Settings that build on the wrong one are refused with it.
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    [Fact]
    public void Development_IsRefusedOutsideLocalhost()
    {
        var error = StartError(new() { ["App:PublicUrl"] = "https://account.example.com" });

        error.Should().BeOfType<OptionsValidationException>().Which.Message.Should().Contain("App:Environment=Development");
        StartError(new() { ["App:PublicUrl"] = "https://account.example.com", ["App:Environment"] = "Production" }).Should().BeNull();
        StartError(new() { ["App:PublicUrl"] = "http://127.0.0.1:8300" }).Should().BeNull();
    }

    [Fact]
    public void LinksThatArentHttpUrls_StopStartup()
    {
        StartError(new() { ["App:ProductLinks:chaox:SiteUrl"] = "javascript:alert(1)" })
            .Should().BeOfType<OptionsValidationException>().Which.Message
            .Should().Contain("App:ProductLinks:chaox:SiteUrl must be empty or an absolute http(s) URL");
        StartError(new() { ["App:ProductLinks:chaox:AppUrl"] = "app.chaox.io", ["App:ProductLinks:chaox:SiteUrl"] = "/chaox" })
            .Should().BeOfType<OptionsValidationException>().Which.Message
            .Should().Contain("App:ProductLinks:chaox:AppUrl, App:ProductLinks:chaox:SiteUrl must be empty");
        StartError(new()
        {
            ["App:ProductLinks:chaox:AppUrl"] = "https://app.chaox.example",
            ["App:ProductLinks:chaox:SiteUrl"] = "",
        }).Should().BeNull();
    }

    [Fact]
    public void WithoutKeycloak_StartupStops()
    {
        StartError(new() { ["Keycloak:BaseUrl"] = "", ["Keycloak:ClientSecret"] = "" })
            .Should().BeOfType<OptionsValidationException>().Which.Message
            .Should().Contain("Keycloak:BaseUrl").And.Contain("Keycloak:ClientSecret");
    }

    [Fact]
    public void OnlyOperators_MayHaveNoLimits()
    {
        StartError(new() { ["Operator:Subjects:0"] = "someone", ["Operator:Unlimited:0"] = "someone-else" })
            .Should().BeOfType<OptionsValidationException>().Which.Message.Should().Contain("Operator:Unlimited");
        StartError(new() { ["Operator:Subjects:0"] = "someone", ["Operator:Unlimited:0"] = "someone" }).Should().BeNull();

        // An operator of Administration counts too, also with access delegated to it.
        var delegated = ProviderRequests.Settings(new AdministrationGrant
        {
            Subject = "someone", Permissions = ["entitlements.read"], GrantInstances = ["ayrport"]
        });
        delegated["Administration:ManageAccess"] = "true";
        delegated["Operator:Unlimited:0"] = "someone";
        StartError(delegated).Should().BeNull();
    }

    [Theory]
    [InlineData("Privacy:HashSecret")]
    [InlineData("Privacy:PreviousHashSecrets:0")]
    public void ShortPrivacyKeys_StopStartup(string setting)
    {
        StartError(new() { [setting] = "too-short" }).Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain("at least 32 characters");
        StartError(new() { [setting] = new string('x', 32) }).Should().BeNull();
    }

    [Fact]
    public void AMissingCatalog_StopsStartup()
    {
        var missing = Path.Combine(AppContext.BaseDirectory, "no-such-catalog.json");

        StartError(new() { ["Catalog:Path"] = missing })
            .Should().BeOfType<OptionsValidationException>().Which.Message.Should().Contain("no-such-catalog.json can't be read: it doesn't exist");
    }

    [Fact]
    public void AnInvalidCatalog_StopsStartup()
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"broken-catalog-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, "{ \"Tiers\": ");
        try
        {
            StartError(new() { ["Catalog:Path"] = path })
                .Should().BeOfType<OptionsValidationException>().Which.Message.Should().Contain("can't be read");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task TheCatalogIsTheFile_NotMergedWithConfiguration()
    {
        await using var factory = new AccountsApiFactory(new Dictionary<string, string?>
        {
            ["Catalog:Products:extra:Name"] = "Extra",
            ["Catalog:Products:chaox:FreeEnabled"] = "false"
        });

        var config = await factory.CreateClient().GetJsonAsync("/api/config");

        config.GetProperty("settings").GetProperty("products").EnumerateArray().Select(p => p.Str("key")).Should().Equal("arxtic", "ayrport", "biostox", "caxadia", "chaox", "xygnal");
        var ada = new TestUser(factory, "Ada");
        var personal = (await ada.MeAsync()).GetProperty("workspaces")[0].Str("id");
        (await ada.Client.GetJsonAsync($"/api/workspaces/{personal}/entitlements")).GetProperty("products")
            .EnumerateArray().Should().OnlyContain(p => p.GetProperty("included").GetBoolean());
    }

    [Fact]
    public void Stripe_NeedsItsSecrets_AndStripeMockOnlyInDevelopment()
    {
        StartError(new() { ["Billing:Provider"] = "stripe" })
            .Should().BeOfType<OptionsValidationException>().Which.Message
            .Should().Contain("Stripe:ApiKey is required").And.Contain("Stripe:WebhookSecret is required");
        var keys = new Dictionary<string, string?>
        {
            ["Billing:Provider"] = "stripe", ["Stripe:ApiKey"] = "rk_test_x", ["Stripe:WebhookSecret"] = "whsec_x",
            ["Stripe:ApiBase"] = "http://127.0.0.1:1"
        };
        StartError(keys).Should().BeNull("stripe-mock in Development");
        StartError(new(keys) { ["App:Environment"] = "Production" })
            .Should().BeOfType<OptionsValidationException>().Which.Message.Should().Contain("Stripe:ApiBase (stripe-mock)");
        StartError(new() { ["Billing:Provider"] = "none", ["Stripe:ApiBase"] = "http://127.0.0.1:1", ["App:Environment"] = "Production" })
            .Should().BeNull("Stripe settings don't matter with billing off");
    }

    [Fact]
    public void Stripe_NeedsSomethingToSell()
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"catalog-no-billing-{Guid.NewGuid():N}.json");
        var catalog = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(AccountsApiFactory.CatalogPath))!.AsObject();
        catalog.Remove("Billing");
        File.WriteAllText(path, catalog.ToJsonString());
        try
        {
            StartError(new() { ["Catalog:Path"] = path, ["Billing:Provider"] = "stripe", ["Stripe:ApiKey"] = "rk_test_x", ["Stripe:WebhookSecret"] = "whsec_x" })
                .Should().BeOfType<OptionsValidationException>().Which.Message.Should().Contain("needs Catalog Billing:Items");
        }
        finally
        {
            File.Delete(path);
        }
    }
}
