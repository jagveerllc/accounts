using System.Reflection;
using System.Text.RegularExpressions;
using Accounts.Api.Auth;
using Accounts.Application.Profiles;
using Accounts.Application.Administration;
using System.Text.Json.Serialization;
using Accounts.Application.Billing;
using Accounts.Application.BugReports;
using Accounts.Application.Catalog;
using Accounts.Application.Commerce;
using Accounts.Application.Common;
using Accounts.Application.Connectors;
using Jagveer.Platform.Runtime;
using Microsoft.Extensions.Options;

namespace Accounts.Api.Endpoints;

/// <summary>
/// <c>GET /api/config</c>: everything the account center needs before it bootstraps. Anonymous; never secrets.
/// </summary>
public static class ConfigEndpoints
{
    /// <summary>The informational version without build metadata. CI stamps it with <c>-p:Version=...</c>.</summary>
    public static string AppVersion { get; } = ResolveVersion();

    public static void MapConfigEndpoints(this IEndpointRouteBuilder app)
    {
        var administration = app.ServiceProvider.GetRequiredService<IOptions<AdministrationOptions>>().Value;
        var support = app.ServiceProvider.GetRequiredService<IOptions<ProfileSupportOptions>>().Value;
        var instance = InstanceConfigurationReader.ReadAccounts(app.ServiceProvider.GetRequiredService<IConfiguration>());
        instance = instance with { Links = instance.Links.ToDictionary(link => link.Key, link => link.Value.Replace("{ref}", GitRef(AppVersion))) };
        app.MapGet("/config", (IOptions<AppOptions> options, IOptions<SignInOptions> signIn, IOptions<BillingOptions> billing,
                CatalogRuntime runtime, IOptions<MarketplaceOptions> marketplace, IOptions<BugReportOptions> bugReports, ProductCatalog catalog, ConnectorRegistry connectors) => new
            {
                App = new { Name = instance.Instance.Name ?? "Jagveer account", Version = AppVersion },
                SignIn = new { Authority = signIn.Value.Issuer, SignInOptions.ClientId },
                Account = new { Account = options.Value.PublicUrl },
                Customization = instance,
                BugReports = bugReports.Value.Open,
                Settings = PublicSettings.Create(options.Value, signIn.Value, billing.Value, marketplace.Value, catalog, connectors)
                    with
                    {
                        SupportOrigin = support.LegacyDisabled ? support.PublicOrigin : null,
                        CatalogRevision = runtime.Revision,
                        AccessDelegated = administration.ManageAccess,
                        MarketplaceDelegated = administration.ManageMarketplace
                    }
            })
            .AllowAnonymous()
            .WithTags("Config");
    }

    /// <summary>
    /// What <c>{ref}</c> in a link stands for, as in every app: the release's tag, the commit of a build between releases, or
    /// <c>main</c> on a developer's computer.
    /// </summary>
    public static string GitRef(string version) =>
        Regex.Match(version, @"\.sha-([0-9a-f]{7,40})\z") is { Success: true } build ? build.Groups[1].Value
        : version.EndsWith("-dev", StringComparison.Ordinal) ? "main" : "v" + version;

    private static string ResolveVersion()
    {
        var version = typeof(ConfigEndpoints).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var metadata = version.IndexOf('+');
        return metadata >= 0 ? version[..metadata] : version;
    }
}

/// <summary>The account center's own settings in <c>GET /api/config</c>. The rest of the document is the same in every app.</summary>
/// <param name="Products">The listed products of the catalog.</param>
/// <param name="ReturnUrlOrigins">Where <c>?return=</c> may lead. An unlisted product's address isn't told to everyone.</param>
/// <param name="Billing">Plans and payments (<c>Billing:Provider=stripe</c>). Off: there is nothing to choose or pay.</param>
/// <param name="Marketplace">The creator marketplace is on.</param>
/// <param name="Connectors">People can connect assistants.</param>
/// <param name="LinkedAccounts">The realm has an external sign-in provider.</param>
/// <param name="DevCredit">The development-only credit grant endpoint is mapped.</param>
public sealed record PublicSettings(IReadOnlyList<PublicProduct> Products,
    IReadOnlyList<string> ReturnUrlOrigins, bool Billing, bool Marketplace, bool Connectors, bool LinkedAccounts, bool DevCredit)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SupportOrigin { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CatalogRevision { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AccessDelegated { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MarketplaceDelegated { get; init; }

    public static PublicSettings Create(AppOptions app, SignInOptions signIn, BillingOptions billing,
        MarketplaceOptions marketplace, ProductCatalog catalog, ConnectorRegistry connectors)
    {
        ProductLinkOptions? Links(string product) => app.ProductLinks.GetValueOrDefault(product);
        var unlisted = catalog.Products.Values.Where(p => !p.Listed).Select(p => Links(p.Key)?.AppUrl?.TrimEnd('/'));
        return new(
            catalog.Products.Values.Where(p => p.Listed).Select(p => new PublicProduct(
                p.Key, p.ProductId, p.Name, AppOptions.Link(Links(p.Key)?.AppUrl), AppOptions.Link(Links(p.Key)?.SiteUrl))
            {
                Marketplace = marketplace.Enabled && p.Marketplace is { } sold ? new(
                    marketplace.CreatorMarketplace && marketplace.CreatorProducts.Contains(p.Key) ? sold.SellAt : null,
                    [.. sold.Items.Select(item => new PublicItem(item.Type, item.Name, item.Page))]) : null
            }).ToList(),
            app.NormalizedReturnUrlOrigins().Except(unlisted.OfType<string>(), StringComparer.OrdinalIgnoreCase).ToList(),
            billing.Enabled, marketplace.Enabled, connectors.Enabled, signIn.LinkedAccounts, app.IsDevelopment);
    }
}

/// <param name="AppUrl">The product's app in this environment (<c>App:ProductLinks:&lt;key&gt;:AppUrl</c>), or null.</param>
/// <param name="SiteUrl">The product's website in this environment (<c>App:ProductLinks:&lt;key&gt;:SiteUrl</c>), or null.</param>
public sealed record PublicProduct(string Key, string ProductId, string Name, string? AppUrl, string? SiteUrl)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PublicMarketplace? Marketplace { get; init; }
}

/// <summary>What people sell in a product, for the names of what somebody bought and the way back to it.</summary>
/// <param name="SellAt">The product's page to sell something, while creators can.</param>
public sealed record PublicMarketplace(string? SellAt, IReadOnlyList<PublicItem> Items);

/// <param name="Page">The product's page of one, with <c>{id}</c> where its ID goes.</param>
public sealed record PublicItem(string Type, string Name, string? Page);
