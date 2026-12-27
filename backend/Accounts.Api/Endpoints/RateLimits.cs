using System.Threading.RateLimiting;
using Accounts.Application.Common;
using Jagveer.Platform.Runtime.RateLimits;
using Microsoft.AspNetCore.RateLimiting;

namespace Accounts.Api.Endpoints;

/// <summary>Rate limit policies. Partitioned by account (<c>sub</c>) when signed in, else by client address.</summary>
public static class RateLimits
{
    public const string Anonymous = "anonymous";
    public const string Directory = "directory";
    public const string Writes = "writes";

    /// <summary>
    /// Hosted assistants registering and renewing their connections. All their users share a few addresses, and what
    /// they send is a random secret, so this only bounds the load.
    /// </summary>
    public const string Assistants = "assistants";

    /// <summary>An app asking about the assistants' tokens it receives, so that a flood on one app stays with that app.</summary>
    public const string Introspection = "introspection";

    /// <summary>Pages that ask Stripe each time they are read: Stripe limits the whole installation's requests.</summary>
    public const string StripeReads = "stripe-reads";

    /// <summary>Whole-account exports (Download your data): 5 per 10 minutes per account.</summary>
    public const string Exports = "exports";

    public const string StripeWebhook = "stripe-webhook";

    public static readonly string[] All = [Anonymous, Directory, Writes, Assistants, Introspection, StripeReads, StripeWebhook, Exports];

    public static IServiceCollection AddAccountsRateLimits(this IServiceCollection services) =>
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // Counted per policy for GET /metrics.
            options.OnRejected = (context, _) =>
            {
                var policy = context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
                context.HttpContext.RequestServices.GetService<OperationalMetrics>()?.RateLimitRejected(policy ?? "unknown");
                return ValueTask.CompletedTask;
            };
            options.AddPolicy(Anonymous, context => Window(context, 30));
            // People at one address may try several handles. Keep this separate from invitation previews.
            options.AddPolicy(Directory, context => Window(context, 300));
            options.AddPolicy(Writes, context => Window(context, 60));
            options.AddPolicy(Assistants, context => Window(context, 3000));
            options.AddPolicy(Introspection, context => Window(context, 6000));
            options.AddPolicy(StripeWebhook, context => Window(context, 3000));
            options.AddPolicy(StripeReads, context => Window(context, 60));
            options.AddPolicy(Exports, context => Window(context, 5, TimeSpan.FromMinutes(10)));
        });

    private static RateLimitPartition<string> Window(HttpContext context, int permits, TimeSpan? window = null) =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.User.FindFirst("sub")?.Value ?? RateLimitSetup.AddressOf(context),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits, Window = window ?? TimeSpan.FromMinutes(1), QueueLimit = 0
            });
}
