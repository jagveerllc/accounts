using System.Text.RegularExpressions;

namespace Accounts.Application.Catalog;

/// <summary>
/// What people can sell in an app, once an installation turns the creator marketplace on for it
/// (<c>Marketplace:CreatorProducts</c>). It is all that Accounts knows about the app's works.
/// </summary>
public sealed record MarketplaceDescriptor
{
    /// <summary>The app's page where people publish their work and set its price, such as <c>/studio</c>.</summary>
    public string? SellAt { get; init; }

    public required MarketplaceItem[] Items { get; init; }

    public MarketplaceItem? Find(string? type) => Items.FirstOrDefault(item => item.Type == type);

    internal bool Valid => Items is { Length: > 0 and <= 40 } && Items.All(item => item is { Valid: true }) &&
        Items.DistinctBy(item => item.Type).Count() == Items.Length && (SellAt == null || MarketplaceItem.IsPath(SellAt));
}

/// <summary>One type of work, such as a poem.</summary>
/// <param name="Type">The app's name for it, which a listing and a purchase keep.</param>
/// <param name="Name">What people call it: "Poem".</param>
/// <param name="Page">The app's page of one, with <c>{id}</c> where its ID goes. Without it nothing links to what was bought.</param>
/// <param name="TaxCode">Stripe's code for how it is taxed. Without it, that of digital goods in general.</param>
public sealed partial record MarketplaceItem(string Type, string Name, string? Page = null, string? TaxCode = null)
{
    private const string Id = "{id}";

    /// <summary>"General - Electronically Supplied Services" of Stripe Tax.</summary>
    public const string DigitalGoods = "txcd_10000000";

    /// <summary>The address of a work: its resource ends with <c>-</c> and the 32 hexadecimal digits of the ID that its page has.</summary>
    public Uri? PageOf(string resource, Uri app) =>
        Page != null && resource.Length > 33 && resource[^33] == '-' && Guid.TryParseExact(resource.AsSpan(resource.Length - 32), "N", out var id)
            ? new Uri(app, Page.Replace(Id, id.ToString("D"), StringComparison.Ordinal)) : null;

    internal bool Valid => CatalogOptionsValidator.ValidId(Type) && Name is { Length: > 0 and <= 40 } && Name.Trim() == Name &&
        !Name.Any(char.IsControl) && (TaxCode == null || StripeTaxCode().IsMatch(TaxCode)) &&
        (Page == null || Page.Split(Id) is [var before, var after] && IsPath(before + "0" + after));

    internal static bool IsPath(string path) => AppPath().IsMatch(path);

    [GeneratedRegex(@"\A(/[A-Za-z0-9_-]+)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex AppPath();

    [GeneratedRegex(@"\Atxcd_[0-9]{8}\z", RegexOptions.CultureInvariant)]
    private static partial Regex StripeTaxCode();
}
