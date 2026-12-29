using Accounts.Application.Catalog;
using Microsoft.Extensions.Configuration;
using Stripe;

namespace Accounts.StripeBootstrap;

/// <summary>scripts/stripe-bootstrap: see docs/billing.md.</summary>
public static class StripeBootstrapProgram
{
    public static async Task<int> Main(string[] args)
    {
        const string usage = """
            Usage: scripts/stripe-bootstrap --catalog <catalog.json> [options]

            Creates or updates, idempotently, what the catalog's Billing section names in the Stripe account of
            STRIPE_API_KEY: products, prices (by lookup key), the on-demand meter, the customer portal configuration and,
            with --webhook-url, the webhook endpoint.

            Options:
              --catalog <path>           The catalog file (the one deployed at Catalog:Path).
              --dry-run                  Only show what would change.
              --replace-changed          Move a lookup key whose price changed in the catalog to a new price.
              --webhook-url <url>        Also create the webhook endpoint (e.g. https://account.jagveer.com/api/stripe/webhook).
              --portal-return-url <url>  The customer portal's default return URL (e.g. https://account.jagveer.com/).
              --live                     Required with a live key (sk_live_ or rk_live_).
              --api-base <url>           Another API base (stripe-mock), for testing the script.

            Environment:
              STRIPE_API_KEY             A secret key, or a restricted key with write access to Products, Prices,
                                         Billing meters, Customer portal and (with --webhook-url) Webhook endpoints.
            """;

        string? catalogPath = null, webhookUrl = null, portalReturnUrl = null, apiBase = null;
        bool dryRun = false, replaceChanged = false, live = false;
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--catalog": catalogPath = Next(); break;
                case "--dry-run": dryRun = true; break;
                case "--replace-changed": replaceChanged = true; break;
                case "--webhook-url": webhookUrl = Next(); break;
                case "--portal-return-url": portalReturnUrl = Next(); break;
                case "--api-base": apiBase = Next(); break;
                case "--live": live = true; break;
                case "-h" or "--help": Console.WriteLine(usage); return 0;
                default: Console.Error.WriteLine($"Unknown option {args[i]}.\n\n{usage}"); return 2;
            }
        }

        var apiKey = Environment.GetEnvironmentVariable("STRIPE_API_KEY");
        if (catalogPath is null || string.IsNullOrWhiteSpace(apiKey))
        {
            Console.Error.WriteLine($"--catalog and STRIPE_API_KEY are required.\n\n{usage}");
            return 2;
        }
        var isLive = apiKey.StartsWith("sk_live_", StringComparison.Ordinal) || apiKey.StartsWith("rk_live_", StringComparison.Ordinal);
        if (isLive && !live)
        {
            Console.Error.WriteLine("STRIPE_API_KEY is a live key: add --live to change the live account.");
            return 2;
        }
        if (apiBase is not null && isLive)
        {
            Console.Error.WriteLine("--api-base is for stripe-mock; it can't be used with a live key.");
            return 2;
        }

        var options = new CatalogOptions { SourcePath = catalogPath };
        if (!System.IO.File.Exists(catalogPath))
        {
            Console.Error.WriteLine($"No catalog file at {catalogPath}.");
            return 2;
        }
        ProductCatalog catalog;
        try
        {
            options.BindFile(catalogPath, stream => new ConfigurationBuilder().AddJsonStream(stream).Build().Bind(options));
            catalog = new ProductCatalog(options);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or FormatException or IOException or System.Text.Json.JsonException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }

        var stripe = new StripeClient(apiKey, apiBase: apiBase, meterEventsBase: apiBase, filesBase: apiBase, connectBase: apiBase);
        Console.WriteLine($"{(dryRun ? "Dry run against" : "Updating")} the {(isLive ? "LIVE" : "test")} Stripe account" +
                          $"{(apiBase is null ? "" : $" at {apiBase}")} from {catalogPath}:");
        try
        {
            var result = await new Bootstrapper(stripe, Console.Out)
                .RunAsync(new BootstrapOptions(catalog, dryRun, replaceChanged, webhookUrl, portalReturnUrl));
            Console.WriteLine();
            Console.WriteLine($"{result.Created} to create, {result.Updated} to update, {result.Unchanged} unchanged, {result.Differs} differ from the catalog.");
            if (result.PortalConfigurationId is not null)
                Console.WriteLine($"Set Stripe:PortalConfigurationId={result.PortalConfigurationId}");
            if (result.WebhookSecret is not null)
                Console.WriteLine($"Set the secret stripe-webhook-secret (Stripe:WebhookSecret) to the new endpoint's signing secret: {result.WebhookSecret}");
            return result.Differs > 0 ? 3 : 0;
        }
        catch (StripeException ex)
        {
            Console.Error.WriteLine($"Stripe refused a request: {ex.StripeError?.Message ?? ex.Message}");
            return 1;
        }
    }
}
