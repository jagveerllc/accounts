using System.Text.RegularExpressions;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Domain.Commerce;
using Jagveer.Platform.Contracts.Accounts;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Commerce;

/// <summary>Optional checkout guard for installations which publish fixed seller terms.</summary>
public sealed record CreatorPolicyPin(string Terms, int BasisPoints, long MinimumCents, long MaximumCents,
    long PayoutCents, int HoldDays, int RefundDays)
{
    public bool Matches(string agreement, CreatorPolicy policy) =>
        agreement == Terms && policy == new CreatorPolicy(BasisPoints, MinimumCents, MaximumCents,
            PayoutCents, HoldDays, RefundDays, policy.Revision);
}

public sealed class DeliveryCheckOptions
{
    public string Url { get; init; } = "";
    public string Secret { get; init; } = "";
    /// <summary>Accepts an http address, for a product on the same protected private network.</summary>
    public bool AllowPrivateHttp { get; init; }
    public bool Valid => Uri.TryCreate(Url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || AllowPrivateHttp && uri.Scheme == Uri.UriSchemeHttp) &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        Secret is { Length: >= 32 and <= 256 } && Secret.All(c => c is >= '!' and <= '~');
}

public sealed record SaleOffer
{
    public string Product { get; init; } = "";
    public string Resource { get; init; } = "";
    public string Label { get; init; } = "";
    public string Kind { get; init; } = ""; // sale, tip, monthly, yearly
    public string CreatorSub { get; init; } = "";
    public string Currency { get; init; } = "";
    public long Amount { get; init; }
    public int Revision { get; init; }
    public bool Enabled { get; init; }
    public bool Recurring => Kind is "monthly" or "yearly";

    public bool RequiresOperatorDeliveryCheck(ProductCatalog catalog) =>
        Kind != "tip" && catalog.Products.GetValueOrDefault(Product)?.Marketplace != null;
}

public sealed record PayoutRoute
{
    public string OperatorCountry { get; init; } = "";
    public string CreatorCountry { get; init; } = "";
    public string Currency { get; init; } = "";
    public string SettlementCurrency { get; init; } = "";
    public bool Approved { get; init; }
    public bool FullAgreement { get; init; }
    public string BankCountry { get; init; } = "";
    public int MaxDelayDays { get; init; }
    public string Evidence { get; init; } = "";
}

/// <summary>
/// The <c>Marketplace</c> configuration section (docs/configuration.md): creators' sales and payouts, off by default.
/// </summary>
public sealed class MarketplaceOptions
{
    public const string SectionName = "Marketplace";

    public bool Enabled { get; set; }
    public bool Live { get; set; }
    public bool CreatorMarketplace { get; set; }
    public string CreatorTerms { get; set; } = "";
    public string CreatorTermsUrl { get; set; } = "";
    public CreatorPolicyPin? ExpectedCreatorPolicy { get; set; }
    public bool MatchesAgreement(CreatorPolicy policy) =>
        ExpectedCreatorPolicy == null || ExpectedCreatorPolicy.Matches(CreatorTerms, policy);
    public Dictionary<string, DeliveryCheckOptions> DeliveryChecks { get; set; } = new(StringComparer.Ordinal);
    public string[] CreatorProducts { get; set; } = [];
    public bool AcceptOrders { get; set; }
    public bool ReleaseTransfers { get; set; }
    /// <summary>Sets the Stripe account's minimum balance to what creators are still owed, so that it isn't paid out to the operator.</summary>
    public bool ReserveShares { get; set; }
    public string InstallationId { get; set; } = "";
    public string OperatorCountry { get; set; } = "";
    public string PlatformAccount { get; set; } = "";
    public string PublishableKey { get; set; } = "";
    public int RefundDays { get; set; } = 14;
    public PayoutRoute[] Routes { get; set; } = [];
    public Dictionary<string, SaleOffer> Offers { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, FeeSchedule> SaleFees { get; set; } = new();
    public Dictionary<string, FeeSchedule> TipFees { get; set; } = new();
    /// <summary>What the operator files with tax authorities, for the tax page in Administration.</summary>
    public TaxTask[] TaxTasks { get; set; } = [];

    // Stripe Connect standard cross-border route, reviewed with the 2026-11-18 API.
    private static readonly HashSet<string> CrossBorder =
        new("AT AU BE BG CA CH CY CZ DE DK EE ES FI FR GB GR HR HU IE IT LI LT LU LV MT NL NO PL PT RO SE SG SI SK US".Split(' '), StringComparer.Ordinal);
    public Dictionary<string,long> MinimumPurchase { get; set; } = new();

    public FeeSchedule Fee(SaleOffer offer) => (offer.Kind == "tip" ? TipFees : SaleFees)[offer.Currency];

    public bool Permits(string country, string currency, int days) =>
        Routes.Any(r => r.Approved && r.OperatorCountry == OperatorCountry && r.CreatorCountry == country &&
            r.Currency == currency && days <= r.MaxDelayDays && r.Evidence.Trim().Length > 0 &&
            (country == OperatorCountry || (r.FullAgreement && CrossBorder.Contains(country) && CrossBorder.Contains(OperatorCountry))));

    public bool CanEnroll(string subject, string country) =>
        Offers.Values.Any(o => o.CreatorSub == subject && Permits(country, o.Currency, RefundDays));

    /// <summary>What is wrong with an enabled marketplace's settings, one line per problem naming its key.</summary>
    public IEnumerable<string> Problems()
    {
        static bool Key(string? s) => s != null && Regex.IsMatch(s, @"\A[a-z0-9][a-z0-9_-]{0,62}\z");
        static bool Country(string? s) => s is { Length: 2 } && s.All(char.IsAsciiLetterUpper);
        static bool Currency(string? s) => s is { Length: 3 } && s.All(char.IsAsciiLetterLower);

        if (CreatorMarketplace)
        {
            if (AcceptOrders && CreatorProducts.Any(p => !DeliveryChecks.TryGetValue(p, out var check) || !check.Valid))
                yield return "Configure an HTTPS DeliveryChecks URL (or AllowPrivateHttp) and a private key for each creator product before accepting orders.";
            if (OperatorCountry != "US" || !Permits("US", "usd", 14) ||
                !Routes.Any(r => r.CreatorCountry == "US" && r.Currency == "usd" && r.SettlementCurrency == "usd"))
                yield return "Creator sales require an approved US dollar settlement route for at least 14 days.";
            if (!Key(CreatorTerms) || !Uri.TryCreate(CreatorTermsUrl, UriKind.Absolute, out var url) ||
                url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length > 0 || url.Fragment.Length > 0 ||
                url.Query.Length > 0 || CreatorTermsUrl.Length > 500)
                yield return "Provide a version ID and stable HTTPS address for the creator agreement.";
            if (CreatorProducts.Length == 0 || CreatorProducts.Any(p => !Key(p)) ||
                CreatorProducts.Distinct().Count() != CreatorProducts.Length)
                yield return "Configure distinct eligible marketplace product instances.";
        }
        if (TaxTasks.Any(t => !t.Valid) || TaxTasks.Select(t => t.Id).Distinct().Count() != TaxTasks.Length)
            yield return "Marketplace:TaxTasks need distinct Ids (lowercase letters, digits and -), a Label, a From on the first of a month, " +
                "Months of 1, 3 or 12, DueDays of 0 to 300 and, for sales tax, a Region such as US-WA.";
        if (!Key(InstallationId))
            yield return "Marketplace:InstallationId must be lowercase letters, digits, - and _ (at most 63).";
        if (!Country(OperatorCountry))
            yield return "Marketplace:OperatorCountry must be a two-letter country code in capitals.";
        if (RefundDays is < 0 or > 365)
            yield return "Marketplace:RefundDays must be 0 to 365.";
        if (!PlatformAccount.StartsWith("acct_", StringComparison.Ordinal))
            yield return "Marketplace:PlatformAccount must be the operator's Stripe account (acct_...).";
        if (!PublishableKey.StartsWith(Live ? "pk_live_" : "pk_test_", StringComparison.Ordinal))
            yield return $"Marketplace:PublishableKey must be a {(Live ? "live (pk_live_...)" : "test (pk_test_...)")} key, as Marketplace:Live says.";

        for (var i = 0; i < Routes.Length; i++)
        {
            var r = Routes[i];
            var key = $"Marketplace:Routes:{i}";
            if (!Country(r.CreatorCountry) || !Currency(r.Currency) || !Currency(r.SettlementCurrency) || r.MaxDelayDays < 0)
                yield return $"{key} needs CreatorCountry (two capitals), Currency and SettlementCurrency (three lowercase letters) and a MaxDelayDays of 0 or more.";
            if (r.OperatorCountry != OperatorCountry)
                yield return $"{key}:OperatorCountry must be Marketplace:OperatorCountry.";
            if (r.BankCountry.Length != 0 && r.BankCountry != r.CreatorCountry)
                yield return $"{key}:BankCountry must be the creator's country.";
            if (r.Approved && string.IsNullOrWhiteSpace(r.Evidence))
                yield return $"{key} is approved without Evidence.";
            if (r.Approved && r.CreatorCountry != OperatorCountry && !r.FullAgreement)
                yield return $"{key} crosses a border, so it needs FullAgreement.";
        }
        foreach (var twice in Routes.GroupBy(r => (r.CreatorCountry, r.Currency)).Where(group => group.Count() != 1))
            yield return $"Marketplace:Routes has more than one route for {twice.Key.CreatorCountry} and {twice.Key.Currency}.";

        foreach (var (id, o) in Offers)
        {
            var key = $"Marketplace:Offers:{id}";
            if (!Key(id) || !Key(o.Product) || !Key(o.Resource))
                yield return $"{key}: the offer's ID, Product and Resource must be lowercase letters, digits, - and _ (at most 63).";
            if (o.Kind is not ("sale" or "tip" or "monthly" or "yearly"))
                yield return $"{key}:Kind must be sale, tip, monthly or yearly.";
            if (o.Revision < 1 || o.Label.Length is < 1 or > 120 || string.IsNullOrWhiteSpace(o.CreatorSub))
                yield return $"{key} needs a Revision of 1 or more, a Label of at most 120 characters and a CreatorSub.";
            if (!CommerceOffer.SupportsCurrency(o.Currency) || o.Amount is < 1 or > 99_999_999)
                yield return $"{key} needs a supported Stripe Currency (three lowercase letters) and an Amount of 1 to 99999999 minor units.";
            else if (!(o.Kind == "tip" ? TipFees : SaleFees).TryGetValue(o.Currency, out var fee))
                yield return $"{key} needs a fee for {o.Currency} in Marketplace:{(o.Kind == "tip" ? "TipFees" : "SaleFees")}.";
            else if (!fee.Valid || fee.Fee(o.Amount) >= o.Amount)
                yield return $"{key}: the fee must be valid and less than the price.";
            else if (MinimumPurchase.TryGetValue(o.Currency, out var floor) && (floor < 1 || o.Amount < floor))
                yield return $"{key}:Amount is under Marketplace:MinimumPurchase:{o.Currency}.";
        }
    }
}

/// <summary>Checks an enabled marketplace's settings against themselves, Stripe's and the catalog. Off: nothing to check.</summary>
public sealed class MarketplaceOptionsValidator(IOptions<BillingOptions> billing, ProductCatalog catalog)
    : IValidateOptions<MarketplaceOptions>
{
    public ValidateOptionsResult Validate(string? name, MarketplaceOptions options)
    {
        if (!options.Enabled) return ValidateOptionsResult.Success;
        var failures = options.Problems().ToList();
        if (options.CreatorMarketplace && options.CreatorProducts.Any(p => !catalog.Products.ContainsKey(p)))
            failures.Add("The creator marketplace must use installed product instances.");
        failures.AddRange(options.CreatorMarketplace ? options.CreatorProducts
            .Where(p => catalog.Products.TryGetValue(p, out var product) && product.Marketplace == null)
            .Select(p => $"Marketplace:CreatorProducts has {p}, whose product descriptor doesn't say what people can sell in it (marketplace.items).") : []);
        if (!billing.Value.Enabled)
            failures.Add("Marketplace:Enabled needs Billing:Provider=stripe.");
        if (catalog.InstallationId != null && catalog.InstallationId != options.InstallationId)
            failures.Add("Marketplace:InstallationId must be the catalog's InstallationId.");
        failures.AddRange(options.Offers.Where(o => !catalog.Products.ContainsKey(o.Value.Product))
            .Select(o => $"Marketplace:Offers:{o.Key}:Product isn't in the catalog."));
        if (options.AcceptOrders)
            failures.AddRange(options.Offers.Values
                .Where(o => o.Enabled && o.RequiresOperatorDeliveryCheck(catalog))
                .Select(o => o.Product).Distinct()
                .Where(p => options.DeliveryChecks.GetValueOrDefault(p) is not { Valid: true })
                .Select(p => $"Marketplace:DeliveryChecks:{p} requires a valid URL and secret before accepting operator orders."));
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
