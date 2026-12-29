using System.Net;
using System.Text;
using System.Text.Json;
using Accounts.Api.Startup;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Accounts.Tests.TestSupport;

/// <summary>The API with <c>Billing:Provider=stripe</c> against <see cref="FakeStripe"/>, plus helpers for checkouts and webhooks.</summary>
public sealed class BillingSetup : IAsyncDisposable
{
    private int _events;

    private BillingSetup(AccountsApiFactory factory, FakeStripe stripe)
    {
        Factory = factory;
        Stripe = stripe;
    }

    public AccountsApiFactory Factory { get; }

    public FakeStripe Stripe { get; }

    public static Dictionary<string, string?> Settings(Dictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Billing:Provider"] = "stripe",
            ["Stripe:ApiKey"] = "rk_test_accounts",
            ["Stripe:WebhookSecret"] = FakeStripe.WebhookSecret
        };
        foreach (var (key, value) in extra ?? [])
            settings[key] = value;
        return settings;
    }

    public static BillingCatalog ExampleCatalog(Action<CatalogOptions>? extension = null)
    {
        var options = new CatalogOptions();
        CatalogFile.LoadInto(options, AccountsApiFactory.CatalogPath);
        extension?.Invoke(options);
        return new ProductCatalog(options).Billing;
    }

    public static BillingSetup Create(
        Dictionary<string, string?>? settings = null, Action<IServiceCollection>? services = null, string? postgresConnectionString = null,
        Action<CatalogOptions>? extension = null)
    {
        FakeStripe? stripe = null;
        var factory = new AccountsApiFactory(Settings(settings), s =>
        {
            s.RemoveAll<IBillingGateway>();
            s.AddSingleton<IBillingGateway>(sp => stripe!);
            if (extension != null)
                s.PostConfigure(extension);
            services?.Invoke(s);
        }, postgresConnectionString);
        stripe = new FakeStripe(factory.Time, ExampleCatalog(extension));
        return new BillingSetup(factory, stripe);
    }

    public ValueTask DisposeAsync() => Factory.DisposeAsync();

    public string NextEventId() => $"evt_{Interlocked.Increment(ref _events):D4}";

    public async Task<HttpResponseMessage> PostEventAsync(string payload, string signature, bool chunked = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/stripe/webhook")
        {
            Content = chunked
                ? new StreamingContent(Encoding.UTF8.GetBytes(payload))
                : new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.TransferEncodingChunked = chunked;
        request.Headers.TryAddWithoutValidation("Stripe-Signature", signature);
        return await Factory.CreateClient().SendAsync(request);
    }

    /// <summary>Events say that they are about real money.</summary>
    public bool LiveEvents { get; set; }

    /// <summary>Sends a signed event and returns the handler's outcome.</summary>
    public async Task<string> SendEventAsync(string type, object dataObject, string? id = null)
    {
        var (payload, signature) = FakeStripe.Event(id ?? NextEventId(), type, dataObject, Factory.Time, live: LiveEvents);
        var body = await ApiExtensions.ReadAsync(await PostEventAsync(payload, signature), HttpStatusCode.OK);
        return body.Str("outcome");
    }

    public static object SubscriptionObject(FakeStripe.FakeSubscription subscription) => new Dictionary<string, object?>
    {
        ["id"] = subscription.Id,
        ["object"] = "subscription",
        ["customer"] = subscription.Customer,
        ["status"] = subscription.Status,
        ["metadata"] = subscription.Metadata
    };

    public static object InvoiceObject(FakeStripe.FakeSubscription subscription, string? id = null) => new Dictionary<string, object?>
    {
        ["id"] = id ?? $"in_{subscription.Id}",
        ["object"] = "invoice",
        ["customer"] = subscription.Customer,
        ["parent"] = new Dictionary<string, object?>
        {
            ["type"] = "subscription_details",
            ["subscription_details"] = new Dictionary<string, object?>
            {
                ["subscription"] = subscription.Id,
                ["metadata"] = subscription.Metadata
            }
        }
    };

    /// <summary>Starts Checkout as <paramref name="owner"/>, pays it in the fake Stripe, and delivers the webhook.</summary>
    public async Task<FakeStripe.FakeSubscription> SubscribeAsync(
        TestUser owner, string workspace, string product, string tier, string interval = "monthly", int? seats = null)
    {
        var checkout = await owner.Client.PostJsonAsync($"/api/workspaces/{workspace}/billing/checkout",
            new { product, tier, interval, seats }, HttpStatusCode.OK);
        var sessionId = FakeStripe.SessionIdFrom(checkout.Str("url"));
        var subscription = Stripe.CompleteSubscriptionCheckout(sessionId);
        var outcome = await SendEventAsync("checkout.session.completed", new Dictionary<string, object?>
        {
            ["id"] = sessionId,
            ["object"] = "checkout.session",
            ["mode"] = "subscription",
            ["client_reference_id"] = workspace,
            ["customer"] = subscription.Customer,
            ["subscription"] = subscription.Id
        });
        if (outcome != "applied")
            throw new InvalidOperationException($"checkout.session.completed was {outcome}");
        return subscription;
    }

    /// <summary>Runs a billing worker step in a scope.</summary>
    public Task<int> RunAsync(IRequest<int> step) =>
        Factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(step));

    public static JsonElement Products(JsonElement entitlements) => entitlements.GetProperty("products");

    public static string? TierOf(JsonElement entitlements, string product) =>
        Products(entitlements).EnumerateArray().First(p => p.Str("product") == product).GetProperty("tier").GetString();
}
