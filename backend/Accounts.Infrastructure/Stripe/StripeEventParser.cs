using System.Text.Json;
using Accounts.Application.Billing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stripe;

namespace Accounts.Infrastructure.Stripe;

/// <summary>A webhook payload that failed signature verification (or isn't an event).</summary>
public sealed class StripeSignatureException : Exception
{
    public StripeSignatureException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>
/// Verifies a webhook's <c>Stripe-Signature</c> (HMAC with <c>Stripe:WebhookSecret</c>, timestamps within 5 minutes)
/// and reads the few fields the handler needs from the raw JSON, which works across API versions.
/// </summary>
public sealed class StripeEventParser
{
    /// <summary>Signatures older or newer than this are refused (replays).</summary>
    public const long ToleranceSeconds = 300;

    private readonly StripeOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<StripeEventParser> _logger;

    public StripeEventParser(IOptions<StripeOptions> options, TimeProvider time, ILogger<StripeEventParser> logger)
    {
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public StripeEventInfo Parse(string payload, string? signature)
    {
        Event verified;
        try
        {
            verified = EventUtility.ConstructEvent(payload, signature ?? "", _options.WebhookSecret, ToleranceSeconds,
                _time.GetUtcNow().ToUnixTimeSeconds(), throwOnApiVersionMismatch: false);
        }
        catch (StripeException ex)
        {
            throw new StripeSignatureException(ex.Message, ex);
        }
        catch (JsonException ex)
        {
            throw new StripeSignatureException("The payload isn't JSON.", ex);
        }
        catch (Newtonsoft.Json.JsonException ex)
        {
            throw new StripeSignatureException("The payload isn't JSON.", ex);
        }
        if (verified.ApiVersion is { } version && version != StripeApi.Version)
            _logger.LogWarning("Stripe event {EventId} uses API version {EventVersion}; this build expects {Version}",
                verified.Id, version, StripeApi.Version);

        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        var data = root.TryGetProperty("data", out var d) && d.TryGetProperty("object", out var o) ? o : default;
        var type = Text(root, "type") ?? verified.Type ?? "";
        var objectType = Text(data, "object");

        string? subscription = objectType switch
        {
            "subscription" => Text(data, "id"),
            "checkout.session" => Text(data, "subscription"),
            "invoice" => Text(data, "parent", "subscription_details", "subscription") ?? Text(data, "subscription"),
            _ => null
        };
        var workspace = Text(data, "metadata", "workspace_id")
                        ?? Text(data, "client_reference_id")
                        ?? Text(data, "parent", "subscription_details", "metadata", "workspace_id");
        var order = Text(data, "metadata", "marketplace_order")
                    ?? Text(data, "parent", "subscription_details", "metadata", "marketplace_order");
        var installation = Text(data, "metadata", "installation")
                    ?? Text(data, "parent", "subscription_details", "metadata", "installation");
        return new StripeEventInfo(verified.Id, type, Text(data, "id"), Text(data, "customer"), subscription, workspace)
        {
            MarketOrder = order == null ? null : Guid.TryParseExact(order, "N", out var id) ? id : Guid.Empty,
            Installation = installation,
            Live = root.TryGetProperty("livemode", out var live) && live.ValueKind == JsonValueKind.True,
            Charge = objectType == "charge" ? Text(data, "id") : Text(data, "charge"),
            ConnectedAccount = Text(root, "account") != null
        };
    }

    private static string? Text(JsonElement element, params string[] path)
    {
        foreach (var name in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element))
                return null;
        }
        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }
}
