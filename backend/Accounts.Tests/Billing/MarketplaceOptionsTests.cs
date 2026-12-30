using Accounts.Api.Startup;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Application.Commerce;
using Accounts.Infrastructure.Stripe;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Accounts.Tests.Billing;

/// <summary>The marketplace's settings are checked at startup, and each problem names the key to change.</summary>
public sealed class MarketplaceOptionsTests
{
    private static MarketplaceOptions Configured()
    {
        var options = new MarketplaceOptions
        {
            Enabled = true, InstallationId = "studio", OperatorCountry = "US", PlatformAccount = "acct_platform",
            PublishableKey = "pk_test_studio",
            Routes = [new PayoutRoute
            {
                OperatorCountry = "US", CreatorCountry = "US", Currency = "usd", SettlementCurrency = "usd",
                Approved = true, Evidence = "Reviewed", MaxDelayDays = 14
            }]
        };
        options.SaleFees["usd"] = new(1000, 0);
        options.Offers["story"] = new SaleOffer
        {
            Product = "ayrport", Resource = "story_one", Label = "Story", Currency = "usd", Amount = 2000,
            CreatorSub = "sub-creator", Kind = "sale", Revision = 1, Enabled = true
        };
        return options;
    }

    [Fact]
    public void A_complete_configuration_has_no_problems() => Configured().Problems().Should().BeEmpty();

    [Theory]
    [InlineData("ayrport", "sale", true)]
    [InlineData("ayrport", "monthly", true)]
    [InlineData("ayrport", "yearly", true)]
    [InlineData("ayrport", "tip", false)]
    [InlineData("chaox", "sale", false)]
    public void Operator_purchases_require_delivery_for_products_with_marketplace_items(
        string product, string kind, bool required)
    {
        var catalog = new CatalogOptions();
        CatalogFile.LoadInto(catalog, AccountsApiFactory.CatalogPath);
        var validator = new MarketplaceOptionsValidator(
            Options.Create(new BillingOptions { Provider = BillingProvider.Stripe }), new ProductCatalog(catalog));
        var options = Configured();
        options.Offers["story"] = options.Offers["story"] with { Product = product, Kind = kind };
        options.TipFees["usd"] = new(0, 0);

        validator.Validate(null, options).Succeeded.Should().BeTrue(); // Orders paused.
        options.AcceptOrders = true;
        validator.Validate(null, options).Failed.Should().Be(required);
        options.DeliveryChecks[product] = new() { Url = "https://delivery.example.test/check" };
        validator.Validate(null, options).Failed.Should().Be(required);
        options.DeliveryChecks[product] = new() { Url = "https://delivery.example.test/check", Secret = new string('k', 32) };
        validator.Validate(null, options).Succeeded.Should().BeTrue();
    }

    public static TheoryData<string, Action<MarketplaceOptions>> Mistakes => new()
    {
        { "Marketplace:Offers:story needs a supported Stripe Currency", o => o.Offers["story"] = o.Offers["story"] with { Currency = "zzz" } },
        { "Marketplace:InstallationId", o => o.InstallationId = "My Studio" },
        { "Marketplace:OperatorCountry", o => o.OperatorCountry = "usa" },
        { "Marketplace:RefundDays", o => o.RefundDays = 400 },
        { "Marketplace:PlatformAccount", o => o.PlatformAccount = "" },
        { "Marketplace:PublishableKey must be a live", o => o.Live = true },
        { "Marketplace:Routes:0 is approved without Evidence", o => o.Routes = [o.Routes[0] with { Evidence = " " }] },
        { "more than one route for US and usd", o => o.Routes = [o.Routes[0], o.Routes[0]] },
        { "Marketplace:Offers:story:Kind", o => o.Offers["story"] = o.Offers["story"] with { Kind = "gift" } },
        { "Marketplace:Offers:story needs a fee for usd in Marketplace:SaleFees", o => o.SaleFees.Clear() },
        { "Marketplace:MinimumPurchase:usd", o => o.MinimumPurchase["usd"] = 5000 }
    };

    [Theory]
    [InlineData("https://ayrport.example.org/api/commerce/delivery-check", false, true)]
    [InlineData("http://ayrport.internal:8080/api/commerce/delivery-check", false, false)]
    [InlineData("http://ayrport.internal:8080/api/commerce/delivery-check", true, true)]
    [InlineData("ftp://ayrport.internal/check", true, false)]
    public void A_delivery_check_needs_https_unless_the_private_network_is_allowed(string url, bool allowed, bool valid) =>
        new DeliveryCheckOptions { Url = url, Secret = new string('k', 32), AllowPrivateHttp = allowed }.Valid.Should().Be(valid);

    [Theory, MemberData(nameof(Mistakes))]
    public void A_mistake_is_one_message_naming_its_key(string expected, Action<MarketplaceOptions> mistake)
    {
        var options = Configured();
        mistake(options);
        options.Problems().Should().Contain(p => p.Contains(expected));
    }

    [Fact]
    public void An_installation_without_the_marketplace_needs_none_of_its_settings()
    {
        using var factory = new AccountsApiFactory();
        factory.Services.GetRequiredService<IOptions<MarketplaceOptions>>().Value.Enabled.Should().BeFalse();
        factory.Services.GetService<MarketplaceStripe>().Should().BeNull();
    }

    [Fact]
    public void Turning_it_on_without_billing_or_a_key_says_what_is_missing()
    {
        using var factory = new AccountsApiFactory(settings: new Dictionary<string, string?> { ["Marketplace:Enabled"] = "true" });
        var error = FluentActions.Invoking(() => factory.CreateClient()).Should().Throw<OptionsValidationException>().Which;
        error.Failures.Should().Contain("Marketplace:Enabled needs Billing:Provider=stripe.")
            .And.Contain(f => f.StartsWith("Marketplace:Enabled needs a Stripe:ApiKey of the test mode"));
    }

    [Theory]
    [InlineData("rk_live_studio", true, true)]
    [InlineData("sk_live_studio", true, true)]
    [InlineData("sk_test_studio", true, false)]
    [InlineData("rk_test_studio", true, false)]
    [InlineData("rk_test_studio", false, true)]
    [InlineData("sk_test_studio", false, true)]
    [InlineData("sk_live_studio", false, false)]
    [InlineData("rk_live_studio", false, false)]
    [InlineData("pk_live_studio", true, false)]
    [InlineData("", false, false)]
    public void Each_mode_needs_a_secret_key_of_its_own(string key, bool live, bool valid) =>
        new MarketplaceKeyValidator(Options.Create(new StripeOptions { ApiKey = key }))
            .Validate(null, new MarketplaceOptions { Enabled = true, Live = live }).Succeeded.Should().Be(valid);
}
