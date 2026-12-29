using System.Text.Json;
using System.Text.Json.Serialization;
using Accounts.Api.Auth;
using Accounts.Api.Endpoints;
using Accounts.Api.Errors;
using Accounts.Api.Health;
using Accounts.Api.Metrics;
using Accounts.Api.Startup;
using Accounts.Application.Common;
using Accounts.Infrastructure;
using Accounts.Infrastructure.Persistence;
using Jagveer.Platform.Runtime.Database;
using Jagveer.Platform.Runtime.Hosting;
using Microsoft.AspNetCore.DataProtection.KeyManagement;

if (args is ["--healthcheck" or "--wait-for-api", ..])
{
    Environment.ExitCode = await ContainerProbe.RunAsync(args);
    return;
}

var builder = WebApplication.CreateBuilder(args);
// The workspace claim can exceed the 32 KiB default for people on many teams.
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestHeadersTotalSize = 64 * 1024);

// Optional free-form settings, loaded last so they override everything else. The Helm chart mounts
// config.extraAppSettings here. The catalog is not configuration: it is its own file (Catalog:Path).
builder.Configuration.AddJsonFile(
    Path.Combine(builder.Environment.ContentRootPath, "config", "appsettings.extra.json"),
    optional: true,
    reloadOnChange: false);

builder.Services.AddHosting<AccountsDbContext>(builder.Configuration);
builder.Services.AddAccountsDatabase(builder.Configuration);
// Database:Migrate=only ends here, before anything that needs more settings.
if (await builder.MigrateOnlyAsync())
    return;

var appOptions = builder.Configuration.GetSection(AppOptions.SectionName).Get<AppOptions>() ?? new AppOptions();
var metricsOptions = builder.Configuration.GetSection(MetricsOptions.SectionName).Get<MetricsOptions>() ?? new MetricsOptions();

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
    options.SerializerOptions.NumberHandling = JsonNumberHandling.AllowReadingFromString;
});
// The API only uses bearer tokens and protects nothing with Data Protection (no cookies, no antiforgery), but
// ASP.NET Core creates a key ring at startup. Keep it in memory so nothing is written to the (read-only) disk.
builder.Services.Configure<KeyManagementOptions>(options => options.XmlRepository = new InMemoryXmlRepository());
builder.Services.AddProblemDetails();
// A body or parameter that can't be read is answered by ApiExceptionHandler too (invalid-request), in every environment.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddOpenApi();

builder.Services.AddHealthChecks().AddCheck<BillingHealthCheck>("billing");

builder.Services.AddAdministration(builder.Configuration);
builder.Services.AddAccountsApplication(builder.Configuration, builder.Environment.ContentRootPath);
builder.Services.AddAccountsInfrastructure(builder.Configuration);
builder.Services.AddAccountsAuthentication(builder.Configuration);
builder.Services.AddAccountsRateLimits();

var app = builder.Build();

app.Services.GetRequiredService<PrivacyHashes>();
await app.MigrateAtStartAsync();
app.LogConfiguration();

app.UseHosting();
if (app.Environment.IsDevelopment())
    app.MapOpenApi();

app.UseExceptionHandler();
app.UseStatusCodePages();
// /v1 only for requests that asked for /v1 (not /api/../v1); the 404 looks like any unknown route's.
app.UseServiceApiPathGuard();
app.UseAdministration();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseInstanceCatalogGuard();

// Probes reach the pods directly; the chart's Ingress/HTTPRoute doesn't route /health.
app.MapHealth();
// Prometheus scrapes the pods directly too; /metrics is never routed publicly (Metrics:Enabled).
if (metricsOptions.Enabled)
    app.MapMetricsEndpoint();

var api = app.MapGroup("/api");
api.MapConfigEndpoints();
api.MapAccountCenterEndpoints(developmentEndpoints: appOptions.IsDevelopment);
api.MapJoiningEndpoints();
api.MapBillingEndpoints();
app.MapMarketplace();
app.MapUsageEndpoints();
app.MapWorkspaceServiceEndpoints();
app.MapConnectorEndpoints();
app.MapEntitlementEndpoints();
app.MapAccountDeletionEndpoints();
app.MapEmailEndpoints();
app.MapReportEndpoints();
app.MapSupportOwnership();
app.MapBugReportEndpoints();
app.MapProfileEndpoints();

app.Run();

/// <summary>Entry point, visible to WebApplicationFactory in tests.</summary>
public partial class Program;
