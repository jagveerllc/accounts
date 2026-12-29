using Accounts.Application.Catalog;
using Microsoft.Extensions.Configuration;
using Stripe;

namespace Accounts.StripeBootstrap;

/// <summary>scripts/stripe-bootstrap: see docs/billing.md.</summary>
public static class StripeBootstrapProgram
{
    public static async Task<int> Main(string[] args)
    {
        if (args is ["catalog", .. var review]) return await CatalogReviewCli.RunAsync(review);
        const string usage = """
            Usage: scripts/stripe-bootstrap --catalog <catalog.json> [options]

            Creates or updates, idempotently, what the catalog's Billing section names in the Stripe account of
            STRIPE_API_KEY: products, prices (by lookup key), the on-demand meter, the customer portal configuration and,
            with --webhook-url, the webhook endpoint.

            Options:
              --catalog <path>           The catalog file (the one deployed at Catalog:Path).
              --dry-run                  Read only (default).
              --apply                    Write only after a clean preflight and account and revision verification.
              --account <acct_...>       Expected Stripe account. Required for writes.
              --revision <SHA256>        Catalog revision printed by a preview. Required for writes.
              --approved <path>          Exact approved proposal. Required for live writes, verified against ACCOUNTS_CATALOG_DATABASE.
              --replace-changed          Preview replacement differences only. Never supported with --apply.
              --webhook-url <url>        Also create the webhook endpoint (e.g. https://account.jagveer.com/api/stripe/webhook).
              --portal-return-url <url>  The customer portal's default return URL (e.g. https://account.jagveer.com/).
              --live                     Required with a live key (sk_live_ or rk_live_).
              --api-base <url>           Another API base (stripe-mock), for testing the script.

            Environment:
              STRIPE_API_KEY             A secret key, or a restricted key with write access to Products, Prices,
                                         Billing meters, Customer portal and (with --webhook-url) Webhook endpoints.
            """;

        string? catalogPath = null, webhookUrl = null, portalReturnUrl = null, apiBase = null;
        bool dryRun = false, replaceChanged = false, live = false, apply = false;
        string? account = null, revision = null, approval = null;
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--catalog": catalogPath = Next(); break;
                case "--dry-run": dryRun = true; break;
                case "--apply": apply = true; break;
                case "--revision": revision = Next(); break;
                case "--approved": approval = Next(); break;
                case "--account": account = Next(); break;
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
        var isTest = apiKey.StartsWith("sk_test_", StringComparison.Ordinal) || apiKey.StartsWith("rk_test_", StringComparison.Ordinal);
        if ((!isTest && !isLive) || isLive != live || apply && (dryRun || string.IsNullOrWhiteSpace(account) ||
            string.IsNullOrWhiteSpace(revision) || isLive && string.IsNullOrWhiteSpace(approval) || replaceChanged))
        {
            Console.Error.WriteLine("Check credential mode and options. Writes require --apply, --account, --revision and for live changes --approved. Use a new lookup key for replacements.");
            return 2;
        }
        dryRun = !apply;
        if (apiBase is not null && (isLive || !Uri.TryCreate(apiBase, UriKind.Absolute, out var mock) ||
            !mock.IsLoopback || mock.Scheme is not ("http" or "https")))
        {
            Console.Error.WriteLine("--api-base is only for loopback stripe-mock with a test key.");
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

        Console.WriteLine($"Catalog revision {catalog.Revision}");
        if (revision != null && catalog.Revision != revision)
        {
            Console.Error.WriteLine("The reviewed catalog revision has changed.");
            return 2;
        }
        if (approval != null)
        {
            try
            {
                var proposal = CatalogReviewCli.ReadProposal(approval);
                if (proposal.Scope != new CommercialScope(catalog.InstallationId ?? "legacy", live ? "production" : "test", account) ||
                    proposal.Catalog.Revision() != catalog.Revision || !await CatalogReviewCli.ApprovedAsync(proposal))
                {
                    Console.Error.WriteLine("Approval does not match the deployment and catalog.");
                    return 2;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or
                System.Data.Common.DbException or ArgumentException or InvalidOperationException)
            {
                Console.Error.WriteLine("Cannot verify catalog approval.");
                return 2;
            }
        }
        var stripe = new StripeClient(apiKey, apiBase: apiBase, meterEventsBase: apiBase, filesBase: apiBase, connectBase: apiBase);
        Console.WriteLine($"{(dryRun ? "Dry run against" : "Updating")} the {(isLive ? "LIVE" : "test")} Stripe account" +
                          $"{(apiBase is null ? "" : $" at {apiBase}")} from {catalogPath}:");
        try
        {
            if (account != null && !await MatchesAccountAsync(stripe, account))
            {
                Console.Error.WriteLine("Wrong Stripe account.");
                return 2;
            }
            var setup = new BootstrapOptions(catalog, dryRun, replaceChanged, webhookUrl, portalReturnUrl);
            if (apply)
            {
                var preview = await new Bootstrapper(stripe, Console.Out).RunAsync(setup with { DryRun = true });
                if (preview.Differs != 0) return 3;
            }
            var result = await new Bootstrapper(stripe, Console.Out).RunAsync(setup);
            Console.WriteLine();
            Console.WriteLine($"{result.Created} to create, {result.Updated} to update, {result.Unchanged} unchanged, {result.Differs} differ from the catalog.");
            if (result.PortalConfigurationId is not null)
                Console.WriteLine($"Set Stripe:PortalConfigurationId={result.PortalConfigurationId}");
            if (result.WebhookSecret is not null)
                Console.WriteLine($"Set the secret stripe-webhook-secret (Stripe:WebhookSecret) to the new endpoint's signing secret: {result.WebhookSecret}");
            return result.Differs > 0 ? 3 : 0;
        }
        catch (InvalidOperationException)
        {
            Console.Error.WriteLine("Provider preflight or catalog ownership check failed.");
            return 1;
        }
        catch (StripeException ex)
        {
            Console.Error.WriteLine($"Stripe refused a request ({ex.HttpStatusCode}).");
            return 1;
        }
    }

    internal static async Task<bool> MatchesAccountAsync(StripeClient client, string account) =>
        account.StartsWith("acct_", StringComparison.Ordinal) && (await new AccountService(client).GetSelfAsync()).Id == account;
}
