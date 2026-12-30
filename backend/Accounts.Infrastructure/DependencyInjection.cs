using Accounts.Application.Accounts;
using Accounts.Application.Abstractions;
using Accounts.Application.Billing;
using Accounts.Application.ClaimSync;
using Accounts.Application.Commerce;
using Accounts.Application.Email;
using Accounts.Application.Profiles;
using Accounts.Infrastructure.Profiles;
using Accounts.Infrastructure.Commerce;
using Accounts.Infrastructure.Email;
using Accounts.Infrastructure.Keycloak;
using Accounts.Infrastructure.Persistence;
using Accounts.Infrastructure.Stripe;
using Jagveer.Platform.Runtime.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure;

public static class DependencyInjection
{
    /// <summary>PostgreSQL. By itself, so that the migration Job needs no other settings.</summary>
    public static IServiceCollection AddAccountsDatabase(this IServiceCollection services, IConfiguration configuration) =>
        services.AddDatabase<AccountsDbContext>(configuration, postgres =>
        {
            postgres.ExecutionStrategy(dependencies => new AccountsExecutionStrategy(dependencies));
            // A workspace loads with its members and its agents in one query, so both come from one snapshot
            // (a few rows per workspace; split queries could mix two states).
            postgres.UseQuerySplittingBehavior(QuerySplittingBehavior.SingleQuery);
        });

    /// <summary>The worker lease, the email sender (<c>Email:Provider</c>), Keycloak and Stripe.</summary>
    public static IServiceCollection AddAccountsInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<IAccountsDbContext>(sp => sp.GetRequiredService<AccountsDbContext>());
        services.AddSingleton<IWorkerLease, PostgresWorkerLease>();
        services.AddSingleton<ClaimSyncSignal>();

        // Email
        services.AddOptions<EmailOptions>().Bind(configuration.GetSection(EmailOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<EmailOptions>, EmailOptionsValidator>();
        services.AddSingleton<IInvitationMailbox, InvitationMailbox>();
        var email = configuration.GetSection(EmailOptions.SectionName).Get<EmailOptions>() ?? new EmailOptions();
        if (email.Provider == EmailProvider.Smtp)
            services.AddSingleton<IEmailSender, SmtpEmailSender>();
        else
            services.AddSingleton<IEmailSender, LogEmailSender>();

        // Keycloak: claims, new users and deletions
        services.AddOptions<KeycloakOptions>().Bind(configuration.GetSection(KeycloakOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<KeycloakOptions>, KeycloakOptionsValidator>();
        services.AddSingleton<KeycloakTokenCache>();
        services.AddHttpClient<KeycloakAdminClient>((sp, client) =>
            client.Timeout = sp.GetRequiredService<IOptions<KeycloakOptions>>().Value.Timeout);
        services.AddTransient<IClaimWriter, KeycloakClaimWriter>();
        services.AddTransient<IIdentityEventSource, KeycloakEventSource>();
        services.AddTransient<IIdentityUserDeleter, KeycloakUserDeleter>();

        // Billing (Stripe). The gateway is the only Stripe client for plans and usage; the marketplace has its own.
        services.AddOptions<StripeOptions>().Bind(configuration.GetSection(StripeOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<StripeOptions>, StripeOptionsValidator>();
        var billing = configuration.GetSection(BillingOptions.SectionName).Get<BillingOptions>() ?? new BillingOptions();
        if (billing.Enabled)
        {
            services.AddHttpClient(StripeBillingGateway.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30));
            services.AddSingleton<IBillingGateway, StripeBillingGateway>();
        }
        else
        {
            services.AddSingleton<IBillingGateway, DisabledBillingGateway>();
        }
        services.AddSingleton<StripeEventParser>();
        services.AddMarketplace(configuration);

        var support = configuration.GetSection("ProfileSupport");
        services.AddOptions<ProfileSupportOptions>().Bind(support)
            .Validate(o => o.Valid(configuration["Administration:SigningKey"]), "Check ProfileSupport endpoint, instance and keys.")
            .ValidateOnStart();
        services.AddScoped<IProfileSupport, ProfileSupportClient>();
        services.AddScoped<ProfileRestrictionProcessor>();
        if (support.Get<ProfileSupportOptions>() is { Enabled: true })
        {
            services.AddHttpClient(ProfileSupportClient.Name, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                client.MaxResponseContentBufferSize = 512 * 1024;
            }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
                new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });
            if (configuration.GetSection(WorkerOptions.SectionName).Get<WorkerOptions>() is not { Enabled: false })
                services.AddHostedService<ProfileRestrictionWorker>();
        }

        return services;
    }

    /// <summary>The creator marketplace (<c>Marketplace:Enabled</c>, off by default).</summary>
    private static void AddMarketplace(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MarketplaceOptions.SectionName);
        services.AddOptions<MarketplaceOptions>().Bind(section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<MarketplaceOptions>, MarketplaceOptionsValidator>();
        services.AddSingleton<IValidateOptions<MarketplaceOptions>, MarketplaceKeyValidator>();
        services.AddScoped<IMarketplaceRecords, MarketplaceRecords>();
        if (section.Get<MarketplaceOptions>() is not { Enabled: true }) return;
        services.AddHttpClient(MarketplaceStripe.Client, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddHttpClient(DeliveryCheck.Client, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(8);
            client.MaxResponseContentBufferSize = 16 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
          .RedactLoggedHeaders(["X-Delivery-Key"]);
        services.AddScoped<DeliveryCheck>();
        // Each installation has a stateless gateway and shares only in-flight payout reads.
        services.AddSingleton<MarketplaceStripe>();
        services.AddSingleton<CreatorPayoutChecks>();
        services.AddScoped<MarketplaceNotices>();
        services.AddScoped<MarketStore>();
        services.AddScoped<IMarketEventRouter>(sp => sp.GetRequiredService<MarketStore>());
        var worker = configuration.GetSection(WorkerOptions.SectionName).Get<WorkerOptions>() ?? new WorkerOptions();
        if (worker.Enabled) services.AddHostedService<MarketplaceWorker>();
    }
}
