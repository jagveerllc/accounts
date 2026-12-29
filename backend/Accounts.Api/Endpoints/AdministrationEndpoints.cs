using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Accounts.Application.Abstractions;
using Accounts.Application.Administration;
using Accounts.Application.Catalog;
using Accounts.Application.Commerce;
using Accounts.Application.Billing;
using Accounts.Infrastructure.Persistence;
using Accounts.Application.Common;
using Accounts.Infrastructure.Commerce;
using Accounts.Application.Accounts;
using Accounts.Domain.Common;
using Accounts.Infrastructure.Stripe;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Accounts.Api.Endpoints;

/// <summary>One private, independently authenticated provider for registered Accounts resources.</summary>
internal static class AdministrationEndpoints
{
    private const string Root = "/internal/administration/v1";
    private sealed record Permission(string Name);
    private sealed record Delegation(AdministrationGrant Grant, string? RequestId, string? BodyDigest);
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, AllowDuplicateProperties = false, MaxDepth = 12,
        NumberHandling = JsonNumberHandling.Strict, RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static IServiceCollection AddAdministration(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AdministrationOptions>().Bind(configuration.GetSection("Administration"))
            .Validate(o => o.Valid(), "Review Administration signing key, instance ID and grants.").ValidateOnStart();
        var settings = configuration.GetSection("Administration").Get<AdministrationOptions>();
        if (configuration.GetValue<bool>("Marketplace:CreatorMarketplace"))
        {
            if (settings is not { Enabled: true, ManageMarketplace: true } ||
                !configuration.GetValue<bool>("Marketplace:Enabled"))
                throw new InvalidOperationException("Creator applications require delegated marketplace review.");
            services.AddScoped<IAdministrationResource, CreatorResource>();
            services.AddScoped<IAdministrationResource, CreatorBalanceResource>();
            services.AddScoped<IAdministrationResource, CreatorRemedyResource>();
            services.AddScoped<IAdministrationResource, TaxResource>();
        }
        // This guard runs before the catalog baseline and the irreversible Support retirement marker,
        // even when workers are off or a test deployment points at a live database.
        if (settings is { Enabled: true, ManageMarketplace: true })
        {
            services.AddHostedService<MarketplaceBinding>();
            services.AddScoped<MarketplaceNotices>();
            services.AddScoped<IAdministrationResource, MarketplaceResource>();
        }
        if (settings is { Enabled: true, ReviewCatalog: true })
        {
            services.AddSingleton<CatalogReviewContext>();
            services.AddScoped<CatalogReviewResource>();
            services.AddScoped<IAdministrationResource>(sp => sp.GetRequiredService<CatalogReviewResource>());
        }
        services.AddSingleton<CatalogRuntime>();
        services.AddHostedService<Baseline>();
        if (settings is { Enabled: true, ManageAccess: true })
        {
            services.AddScoped<IAdministrationResource, AdmissionResource>();
            services.AddScoped<IAdministrationResource, MembershipResource>();
            services.AddScoped<IAdministrationResource, EntitlementResource>();
        }
        services.AddScoped<InvitationConsent>();
        if (settings is { Enabled: true, ManageIdentity: true })
        {
            services.AddScoped<IAdministrationResource, IdentityResource>();
            services.AddScoped<IAdministrationResource, InvitationResource>();
        }
        return services;
    }

    private sealed class MarketplaceBinding(IServiceScopeFactory scopes) : IHostedService
    {
        public async Task StartAsync(CancellationToken ct)
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<MarketStore>().VerifyDelegationAsync(ct);
        }

        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Baseline(IOptions<AdministrationOptions> settings, IServiceScopeFactory scopes) : IHostedService
    {
        public async Task StartAsync(CancellationToken ct)
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<AccountsDbContext>();
            var review = settings.Value is { Enabled: true, ReviewCatalog: true };
            var context = review ? services.GetRequiredService<CatalogReviewContext>() : null;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                if (db.Database.IsNpgsql())
                {
                    await db.Database.ExecuteSqlRawAsync("LOCK TABLE \"CatalogJournal\" IN SHARE ROW EXCLUSIVE MODE", ct);
                    if (context?.Activation != null)
                        await db.Database.ExecuteSqlRawAsync("LOCK TABLE \"WorkspaceBillings\", \"DuplicateSubscriptions\" IN SHARE MODE", ct);
                }
                var activeScope = context?.Activation == null ? "" : context.Scope.Key;
                if (await db.CatalogJournal.AnyAsync(e => e.State == "activated" && e.Scope != activeScope, ct))
                    throw new InvalidOperationException("Restore the active commercial deployment before starting Accounts.");
                if (review) await services.GetRequiredService<CatalogReviewResource>().PinBaselineAsync(ct);
                await transaction.CommitAsync(ct);
            });
        }
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    public static void UseAdministration(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<AdministrationOptions>>().Value;
        if (!options.Enabled) return;
        if (options.ManageMarketplace)
        {
            var market = app.Services.GetRequiredService<IOptions<MarketplaceOptions>>().Value;
            var application = app.Services.GetRequiredService<IOptions<AppOptions>>().Value;
            if (!market.Enabled || market.Live != (options.LiveMarketplace != null) ||
                market.Live && (!options.LiveMarketplace!.Permitted(options, market, application) ||
                    app.Environment.IsDevelopment() ||
                    !app.Services.GetRequiredService<IOptions<StripeOptions>>().Value.ApiKey.StartsWith("rk_live_", StringComparison.Ordinal)))
                throw new InvalidOperationException("Marketplace delegation requires a matching installation, environment and explicit live approval.");
        }
        using var scope = app.Services.CreateScope();
        var resources = scope.ServiceProvider.GetServices<IAdministrationResource>()
            .Select(r => r.Description).OrderBy(r => r.Id, StringComparer.Ordinal).ToArray();
        var permissions = resources.SelectMany(r =>
            r.Actions.Select(a => r.Id + "." + a.Id).Prepend(r.Id + ".read")).ToHashSet(StringComparer.Ordinal);
        if (options.Grants.SelectMany(g => g.Permissions).Any(p => !permissions.Contains(p)))
            throw new InvalidOperationException("Administration grants include an unregistered permission.");

        if (options.ManageAccess)
        {
            var catalog = app.Services.GetRequiredService<ProductCatalog>();
            if (app.Services.GetRequiredService<IOptions<CatalogOptions>>().Value.Products.Values.Any(p => p.OperatorSubjects.Length > 0))
                throw new InvalidOperationException("Replace the products' OperatorSubjects with explicit grants first.");
            foreach (var grant in options.Grants)
            {
                Check("members", grant.MemberInstances);
                Check("entitlements", grant.GrantInstances);
                void Check(string resource, string[] instances)
                {
                    if (grant.Allows(resource + ".read") != (instances.Length > 0) ||
                        instances.Distinct().Count() != instances.Length ||
                        instances.Any(id => !catalog.Products.TryGetValue(id, out var p) || p.CommerceState == "retired"))
                        throw new InvalidOperationException("Use explicit and distinct active instance scopes for each access permission.");
                }
            }
        }
        if (options.Catalog.StripeAccount != null)
        {
            var key = app.Services.GetRequiredService<IOptions<StripeOptions>>().Value.ApiKey;
            var mode = options.Catalog.Environment == "production" ? "live" : "test";
            var environment = app.Services.GetRequiredService<IOptions<AppOptions>>().Value;
            if (options.Catalog.Activation != null && (mode == "live") != (environment.Environment == AppEnvironment.Production))
                throw new InvalidOperationException("Catalog activation mode does not match the application environment.");
            if (options.Catalog.Activation != null && mode == "live")
            {
                if (app.Environment.IsDevelopment() ||
                    !Uri.TryCreate(environment.PublicUrl, UriKind.Absolute, out var url) || url.IsLoopback ||
                    url.Scheme != Uri.UriSchemeHttps || !key.StartsWith("rk_live_", StringComparison.Ordinal))
                    throw new InvalidOperationException("Live activation needs production HTTPS and a restricted live credential.");
            }
            if (!key.StartsWith($"rk_{mode}_", StringComparison.Ordinal) && !key.StartsWith($"sk_{mode}_", StringComparison.Ordinal))
                throw new InvalidOperationException("Catalog review environment does not match the Stripe credential mode.");
        }
        var manifest = AdministrationManifest.Encode(options.InstanceId, resources);
        var pin = Convert.ToHexStringLower(SHA256.HashData(manifest));
        var endpoints = app.MapGroup(Root).ExcludeFromDescription();
        endpoints.MapGet("/manifest", () => Results.Bytes(manifest, "application/json"))
            .WithMetadata(new Permission("manifest"));
        foreach (var resource in resources)
        {
            var route = "/resources/" + resource.Id;
            endpoints.MapGet(route, async (HttpContext http, string? q, string? cursor, CancellationToken ct) =>
            {
                if (q?.Length > 100 || cursor?.Length > 512) throw Invalid();
                var grant = http.Features.GetRequiredFeature<Delegation>().Grant;
                var page = await Resolve(http, resource.Id).ListAsync(grant, q, cursor, ct);
                return Results.Json(page, Wire);
            }).WithMetadata(new Permission(resource.Id + ".read"));
            foreach (var action in resource.Actions)
                endpoints.MapPost(route + "/actions/" + action.Id, (HttpContext http, CancellationToken ct) =>
                    ChangeAsync(http, resource.Id, action, ct)).WithMetadata(new Permission(resource.Id + "." + action.Id));
        }

        var handler = new JsonWebTokenHandler { MaximumTokenSizeInBytes = 8192 };
        var parameters = new TokenValidationParameters
        {
            ValidateLifetime = true, RequireExpirationTime = true, ClockSkew = TimeSpan.FromSeconds(5),
            ValidateIssuer = true, ValidIssuer = "administration",
            ValidateAudience = true, ValidAudience = "administration:" + options.InstanceId,
            IgnoreTrailingSlashWhenValidatingAudience = false, RequireSignedTokens = true,
            ValidateIssuerSigningKey = true, ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            IssuerSigningKey = new SymmetricSecurityKey(Convert.FromBase64String(options.SigningKey))
        };
        app.Use(async (http, next) =>
        {
            if (http.GetEndpoint()?.Metadata.GetMetadata<Permission>() is not { } capability)
            {
                await next(http);
                return;
            }
            http.Response.Headers.CacheControl = "private, no-store";
            var headers = http.Request.Headers;
            if (headers.ContainsKey("Origin") || headers.ContainsKey("Sec-Fetch-Site") ||
                !AuthenticationHeaderValue.TryParse(headers.Authorization, out var auth) ||
                !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || auth.Parameter is not { Length: > 0 } raw ||
                await handler.ValidateTokenAsync(raw, parameters) is not { IsValid: true, SecurityToken: JsonWebToken jwt } ||
                jwt.IsEncrypted || !jwt.Audiences.SequenceEqual([parameters.ValidAudience]) ||
                jwt.Azp != "administration" || jwt.ValidFrom != jwt.IssuedAt ||
                jwt.ValidTo - jwt.IssuedAt != TimeSpan.FromSeconds(45) ||
                !Guid.TryParseExact(jwt.Id, "D", out var jti) || jti == Guid.Empty ||
                !jwt.TryGetPayloadValue<string>("instance", out var instance) || instance != options.InstanceId)
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            if (options.For(jwt.Subject) is not { } grant ||
                !jwt.TryGetPayloadValue<string>("capability", out var operation) || operation != capability.Name ||
                operation != "manifest" && (!jwt.TryGetPayloadValue<string>("manifest_sha256", out var hash) || hash != pin ||
                    !jwt.TryGetPayloadValue<string>("resource_permissions", out var actions) ||
                    !jwt.TryGetPayloadValue<string>("resource_grants_sha256", out var digest) ||
                    (grant = grant.Delegated(operation, actions, digest)) == null) ||
                !await http.RequestServices.GetRequiredService<IAccountsDbContext>().Accounts.AsNoTracking()
                    .AnyAsync(a => a.Sub == grant.Subject && a.DeletedAt == null, http.RequestAborted))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            jwt.TryGetPayloadValue<string>("request_id", out var requestId);
            jwt.TryGetPayloadValue<string>("body_sha256", out var bodyHash);
            http.Features.Set(new Delegation(grant, requestId, bodyHash));
            headers.Remove("Authorization");
            await next(http);
        });
    }

    private static IAdministrationResource Resolve(HttpContext http, string id) =>
        http.RequestServices.GetServices<IAdministrationResource>().Single(m => m.Description.Id == id);

    private static DomainException Invalid() => DomainException.Invalid("validation", "Invalid provider request.");

    private static async Task<IResult> ChangeAsync(HttpContext http, string resource, AdminAction action, CancellationToken ct)
    {
        var actor = http.Features.GetRequiredFeature<Delegation>();
        const int limit = 32 * 1024;
        if (!http.Request.HasJsonContentType() || http.Request.ContentLength > limit) throw Invalid();
        var bytes = new byte[limit + 1];
        var size = await http.Request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, ct);
        if (size > limit) throw Invalid();
        if (Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan(0, size))) != actor.BodyDigest)
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        AdminChange? command;
        try { command = JsonSerializer.Deserialize<AdminChange>(bytes.AsSpan(0, size), Wire); }
        catch (JsonException) { throw Invalid(); }
        if (command == null || command.RequestId == Guid.Empty || command.Reason.Length > 500 ||
            action.RequiresReason && string.IsNullOrWhiteSpace(command.Reason) || command.Reason.Any(char.IsControl) ||
            command.ItemId.Length is 0 or > 128 || command.Revision.Length is 0 or > 128 ||
            !action.Accepts(command.Values)) throw Invalid();
        if (actor.RequestId != command.RequestId.ToString("D")) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return Results.Json(await Resolve(http, resource).ExecuteAsync(actor.Grant, action.Id, command, ct), Wire);
    }
}
