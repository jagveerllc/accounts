using Accounts.Application.Abstractions;
using Accounts.Application.Accounts;
using Accounts.Application.Catalog;
using Accounts.Application.ClaimSync;
using Accounts.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Accounts.Tests.TestSupport;

/// <summary>
/// Hosts the real API in memory. By default the database is an in-memory SQLite database (created from the
/// model), time is a <see cref="FakeTimeProvider"/>, background workers are off, and bearer tokens are
/// validated against <see cref="TestTokens"/>. Pass <c>postgres</c> to run against a real PostgreSQL database
/// with the real migrations instead.
/// </summary>
public sealed class AccountsApiFactory : WebApplicationFactory<Program>
{
    private readonly IReadOnlyDictionary<string, string?> _settings;
    private readonly Action<IServiceCollection>? _configureServices;
    private readonly string? _postgres;
    private readonly SqliteConnection? _sqlite;

    public AccountsApiFactory(
        IReadOnlyDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? configureServices = null,
        string? postgresConnectionString = null)
    {
        _settings = settings ?? new Dictionary<string, string?>();
        _configureServices = configureServices;
        _postgres = postgresConnectionString;
        if (_postgres is null)
        {
            _sqlite = new SqliteConnection("DataSource=:memory:");
            _sqlite.Open();
        }
    }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero));

    /// <summary>
    /// The account center URL in tests. It is on localhost because the tests run with
    /// <c>App:Environment=Development</c> (for the credit grant), which only localhost URLs may use.
    /// </summary>
    public const string PublicUrl = "http://localhost:8300";

    public static string CatalogPath => Path.Combine(AppContext.BaseDirectory, "catalog.example.json");

    /// <summary>Services that change the example catalog after it is read.</summary>
    public static Action<IServiceCollection> Catalog(Action<CatalogOptions> change) =>
        services => services.PostConfigure(change);

    /// <summary>Free doesn't publish, for tests of paid and granted publishing.</summary>
    public static readonly Action<IServiceCollection> NoFreePublishing = Catalog(WithoutFreePublishing);

    public static void WithoutFreePublishing(CatalogOptions catalog)
    {
        var free = catalog.Products["ayrport"].Tiers["free"];
        free.Features = [];
        free.Limits = free.Limits!.Keys.ToDictionary(key => key, key => key == "members" ? free.Limits[key] : 0);
    }

    /// <summary>Caxadia's Free without agents, for the tests of a feature that a plan doesn't have.</summary>
    public static readonly Action<IServiceCollection> NoFreeAgents =
        Catalog(catalog => catalog.Products["caxadia"].Tiers["free"].Features!.Remove("agent_members"));

    /// <summary>
    /// A Free Personal workspace includes 1 USD of usage, whatever the plans offer now: round numbers for tests of the ledger.
    /// </summary>
    public static readonly Action<IServiceCollection> OneDollarFree =
        Catalog(catalog => catalog.Tiers["free"].IncludedUsagePersonalUsd = 1);

    /// <summary>Gives Free teams room for <paramref name="members"/> members in every product.</summary>
    public static Action<IServiceCollection> FreeMemberLimit(int members) => Catalog(catalog =>
    {
        foreach (var product in catalog.Products.Values)
            product.Tiers["free"].Limits!["members"] = members;
    });

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // "Testing" skips appsettings.Development.json, so tests see the shipped defaults.
        builder.UseEnvironment("Testing");
        builder.UseSetting("App:PublicUrl", PublicUrl);
        builder.UseSetting("App:Environment", "Development");
        builder.UseSetting("App:ReturnUrlOrigins:0", "https://app.chaox.test");
        builder.UseSetting("Catalog:Path", CatalogPath);
        builder.UseSetting("Accounts:Issuer", TestTokens.Issuer);
        builder.UseSetting("Keycloak:BaseUrl", "http://keycloak.invalid");
        builder.UseSetting("Keycloak:ClientSecret", "unused");
        builder.UseSetting("Worker:Enabled", "false");
        // Free keeps the example catalog's limits also in the tests that have no Stripe.
        builder.UseSetting("Billing:FreeLimits", "true");
        builder.UseSetting("Database:Migrate", _postgres is null ? "skip" : "startup");
        builder.UseSetting("ConnectionStrings:Database",
            _postgres ?? "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused");
        foreach (var (key, value) in _settings)
            builder.UseSetting(key, value);

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Time);
            services.AddTransient<IStartupFilter, RawTargetFilter>();
            services.AddSingleton<IClaimWriter, FakeIdentityProvider>();
            services.AddSingleton<IIdentityUserDeleter, FakeIdentityProvider>();

            if (_sqlite is not null)
            {
                services.RemoveAll<DbContextOptions<AccountsDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<AccountsDbContext>>();
                // A batch query that takes rows without an order (EF warning 10102) fails the tests.
                services.AddDbContext<AccountsDbContext>(options => options
                    .UseSqlite(_sqlite, sqlite => sqlite.UseQuerySplittingBehavior(QuerySplittingBehavior.SingleQuery))
                    .ConfigureWarnings(w => w.Throw(CoreEventId.RowLimitingOperationWithoutOrderByWarning)));
                services.Insert(0, ServiceDescriptor.Singleton<IHostedService, PrepareInMemoryStore>());
                services.RemoveAll<IWorkerLease>();
                services.AddSingleton<IWorkerLease, InProcessWorkerLease>();
            }

            foreach (var scheme in new[] { "User", "Service" })
            {
                services.PostConfigure<JwtBearerOptions>(scheme, options =>
                {
                    var configuration = new OpenIdConnectConfiguration { Issuer = TestTokens.Issuer };
                    configuration.SigningKeys.Add(TestTokens.SigningKey);
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                    options.TokenValidationParameters.IssuerSigningKey = TestTokens.SigningKey;
                    options.RequireHttpsMetadata = false;
                });
            }

            _configureServices?.Invoke(services);
        });
    }

    /// <summary>Accepts every claim and deletion; a test that looks at them registers its own.</summary>
    private sealed class FakeIdentityProvider : IClaimWriter, IIdentityUserDeleter
    {
        public Task<ClaimWriteResult> WriteAsync(
            string sub, IReadOnlyDictionary<string, string> claimsByProduct, CancellationToken cancellationToken) =>
            Task.FromResult(ClaimWriteResult.Written);

        public Task<IdentityDeleteResult> DeleteAsync(string sub, CancellationToken cancellationToken) =>
            Task.FromResult(IdentityDeleteResult.Deleted);
    }

    // Mirror production: the schema exists before startup checks examine the persisted issuer.
    private sealed class PrepareInMemoryStore(IServiceScopeFactory scopes) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AccountsDbContext>()
                .Database.EnsureCreatedAsync(cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// Kestrel reports the request target as received (<see cref="IHttpRequestFeature.RawTarget"/>), and the /v1 path
    /// guard needs it; TestServer leaves it empty, so requests get the target the client sent. A test that sets it
    /// itself (<c>Server.SendAsync</c>) keeps its own.
    /// </summary>
    private sealed class RawTargetFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (context.Features.Get<IHttpRequestFeature>() is { RawTarget: null or "" } request)
                    request.RawTarget = context.Request.GetEncodedPathAndQuery();
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    public HttpClient ClientFor(string token)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>Runs <paramref name="action"/> with a scoped service provider (database access, handlers).</summary>
    public async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    public Task WithScopeAsync(Func<IServiceProvider, Task> action) =>
        WithScopeAsync<bool>(async sp => { await action(sp); return true; });

    public async Task<int> ProcessClaimSyncAsync() =>
        await WithScopeAsync(sp => sp.GetRequiredService<ClaimSyncProcessor>().ProcessDueAsync(CancellationToken.None));

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (_sqlite is not null)
            await _sqlite.DisposeAsync();
    }
}
