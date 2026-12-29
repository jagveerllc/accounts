using Accounts.Api.Auth;
using Accounts.Application.Accounts;
using Accounts.Application.Administration;
using Accounts.Application.Billing;
using Accounts.Application.BugReports;
using Accounts.Application.Catalog;
using Accounts.Application.ClaimSync;
using Accounts.Application.Common;
using Accounts.Application.Connectors;
using Accounts.Application.Email;
using Accounts.Application.Entitlements;
using Accounts.Application.Invitations;
using Accounts.Application.Moderation;
using Accounts.Application.Notifications;
using Accounts.Application.Profiles;
using Accounts.Application.Usage;
using Accounts.Application.WorkspaceService;
using Accounts.Infrastructure.Keycloak;
using FluentValidation;
using Jagveer.Platform.Runtime;
using MediatR;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Accounts.Api.Startup;

public static class ServiceRegistration
{
    /// <summary>Options (validated on start), MediatR with validation, and the application services.</summary>
    public static IServiceCollection AddAccountsApplication(
        this IServiceCollection services, IConfiguration configuration, string contentRoot)
    {
        // Run before identity, billing or marketplace workers can act on an issuer's subjects.
        services.AddHostedService<InstanceBindings>();
        services.AddScoped<LegacyCutover>();
        services.AddHostedService<LegacyCutoverCheck>();
        services.AddOptions<AppOptions>()
            .Bind(configuration.GetSection(AppOptions.SectionName))
            .Validate(o => AppOptions.IsValidPublicUrl(o.PublicUrl), "App:PublicUrl must be an absolute http(s) URL.")
            .Validate(o => !o.IsDevelopment || AppOptions.IsLocalUrl(o.PublicUrl),
                "App:Environment=Development (which enables the credit grant endpoint) is only allowed when " +
                "App:PublicUrl is on localhost or 127.0.0.1.")
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<AppOptions>, AppLinksValidator>();
        services.AddOptions<BugReportOptions>()
            .Bind(configuration.GetSection(BugReportOptions.SectionName))
            .Configure<IOptions<ProfileSupportOptions>>((o, support) =>
            {
                if (support.Value.LegacyDisabled) o.Email = null;
            })
            .Validate<IInvitationMailbox>((o, mailbox) => !o.Open || mailbox.IsValid(o.Email), "BugReports:Email must be one email address.")
            .ValidateOnStart();
        services.AddOptions<ConnectorOptions>().Bind(configuration.GetSection("Connectors")).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ConnectorOptions>, ConnectorOptionsValidator>();
        services.AddSingleton<ConnectorRegistry>();
        services.AddScoped<ConnectorService>();
        services.AddSingleton(sp => new PrivacyHashes(sp.GetRequiredService<IOptions<KeycloakOptions>>().Value.ClientSecret,
            configuration["Privacy:HashSecret"], configuration.GetSection("Privacy:PreviousHashSecrets").Get<string[]>() ?? []));

        var catalogPath = CatalogFile.ResolvePath(configuration, contentRoot);
        services.AddOptions<CatalogOptions>()
            .Configure(options => CatalogFile.LoadInto(options, catalogPath))
            .PostConfigure(options =>
            {
                // Bound here, not injected: the check of the billing settings reads this catalog.
                var billing = configuration.GetSection(BillingOptions.SectionName).Get<BillingOptions>() ?? new();
                if (billing is { Enabled: false, FreeLimits: false })
                    WithoutBilling.LiftLimits(options);
            })
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<CatalogOptions>, CatalogOptionsValidator>();

        services.AddOptions<UsageOptions>().Bind(configuration.GetSection(UsageOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<UsageOptions>, UsageOptionsValidator>();

        services.AddOptions<InvitationOptions>()
            .Bind(configuration.GetSection(InvitationOptions.SectionName))
            .Validate(o => o.Lifetime > TimeSpan.Zero, "Invitations:Lifetime must be positive.")
            .ValidateOnStart();

        services.AddOptions<ClaimSyncOptions>()
            .Bind(configuration.GetSection(ClaimSyncOptions.SectionName))
            .Validate(o => o.BatchSize > 0 && o.PollInterval > TimeSpan.Zero && o.RetryBaseDelay > TimeSpan.Zero &&
                           o.RetryMaxDelay >= o.RetryBaseDelay,
                "ClaimSync: BatchSize, PollInterval and RetryBaseDelay must be positive, and RetryMaxDelay at least RetryBaseDelay.")
            .ValidateOnStart();
        services.AddOptions<WorkerOptions>().Bind(configuration.GetSection(WorkerOptions.SectionName));
        services.AddOptions<IdentityEventOptions>()
            .Bind(configuration.GetSection(IdentityEventOptions.SectionName))
            .Validate(o => o.PollInterval > TimeSpan.Zero && o.InitialLookback >= TimeSpan.Zero && o.Overlap >= TimeSpan.Zero &&
                           o.PageSize is > 0 and <= 1000 && o.MaxPagesPerRound > 0,
                "Keycloak:Events: PollInterval must be positive, InitialLookback and Overlap not negative, PageSize 1 to 1000.")
            .ValidateOnStart();

        services.AddOptions<BillingOptions>()
            .Bind(configuration.GetSection(BillingOptions.SectionName))
            .Validate(o => o.PastDueGracePeriod >= TimeSpan.Zero && o.PendingChangeLead > TimeSpan.Zero &&
                           o.PendingChangeLead <= TimeSpan.FromDays(1) && o.WorkerInterval > TimeSpan.Zero && o.ReconcileDelay >= TimeSpan.Zero,
                "Billing: PastDueGracePeriod and ReconcileDelay can't be negative, WorkerInterval must be positive, and " +
                "PendingChangeLead must be more than zero and at most a day.")
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<BillingOptions>, BillingCatalogValidator>();
        services.AddOptions<StripeCheckoutOptions>().Bind(configuration.GetSection("Stripe"));
        services.AddOptions<PriceBookOptions>().Bind(configuration.GetSection("Stripe"));

        services.AddMediatR(cfg => cfg.RegisterServicesFromAssemblyContaining<ProductCatalog>());
        services.AddValidatorsFromAssemblyContaining<ProductCatalog>(includeInternalTypes: true);
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(LegacyModerationGuard<,>));
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(ValidationBehavior<,>));

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<OperationalMetrics>();
        services.AddSingleton<ProductCatalog>();
        var billing = configuration.GetSection(BillingOptions.SectionName).Get<BillingOptions>() ?? new BillingOptions();
        if (billing.Enabled)
        {
            // Plans and usage periods come from the subscriptions.
            services.AddScoped<IWorkspacePlanSource, BillingPlanSource>();
            services.AddScoped<IUsagePeriodProvider, BillingUsagePeriodProvider>();
            services.AddHostedService<PriceBookRefreshWorker>();
        }
        else
        {
            services.TryAddSingleton<IWorkspacePlanSource, FreePlanSource>();
            services.TryAddSingleton<IUsagePeriodProvider, CalendarMonthUsagePeriodProvider>();
        }
        services.AddSingleton<PriceBook>();
        services.AddScoped<SubscriptionSync>();
        services.AddScoped<ServingEntitlementService>();
        services.AddScoped<ServingLossFeed>();
        services.AddScoped<OperatorAccess>();
        services.AddScoped<Moderators>();
        services.AddScoped<ModerationEmails>();
        services.AddScoped<AppEmailQueue>();
        services.AddScoped<Handles>();
        services.AddScoped<DeletedAccountUsages>();
        services.AddSingleton(sp => new ReservedHandles(
            sp.GetRequiredService<ProductCatalog>(), InstanceConfigurationReader.ReadAccounts(sp.GetRequiredService<IConfiguration>()).Instance.Name));
        services.AddOptions<OperatorOptions>()
            .Bind(configuration.GetSection(OperatorOptions.SectionName))
            .Validate<IOptions<AdministrationOptions>>((o, administration) =>
                    o.Unlimited.All(s => o.Subjects.Contains(s) || administration.Value.For(s) != null),
                "Operator:Unlimited may only name people of Operator:Subjects or Administration:Grants.")
            .ValidateOnStart();
        services.AddOptions<AdmissionOptions>()
            .Bind(configuration.GetSection("Instance"))
            .Configure<IOptions<OperatorOptions>>((o, operators) => o.Operators = operators.Value.Subjects)
            .Configure<IOptions<AdministrationOptions>>((o, administration) =>
                o.ManagedAccess = administration.Value.Enabled && administration.Value.ManageAccess)
            .Validate(o => o.Admission is "open" or "invite" or "approval" or "closed",
                "Instance:Admission must be open, invite, approval or closed.")
            .Validate(o => o.Admission == "open" || o.ManagedAccess || o.Operators.Length > 0,
                "A restricted installation requires explicit Operator:Subjects.")
            .Validate(o => o.Operators.Concat(o.ApprovedSubjects).Concat(o.InvitedSubjects)
                .All(s => !string.IsNullOrWhiteSpace(s) && s.Length <= 255 && s == s.Trim() && !s.Any(char.IsControl)),
                "Invalid operator or admission subject.")
            .ValidateOnStart();
        services.AddScoped<BillingView>();
        services.AddScoped<LedgerGrants>();
        services.AddScoped<DuplicateResolver>();
        services.AddScoped<OpenCheckouts>();
        services.AddScoped<DeletedWorkspaceSubscriptions>();
        services.AddScoped<EntitlementService>();
        services.AddScoped<WorkspacesClaimBuilder>();
        services.AddScoped<WorkspaceStates>();
        services.AddSingleton<CatalogFingerprint>();
        services.AddScoped<ClaimSyncProcessor>();
        services.AddScoped<IdentityDeletionProcessor>();
        services.AddScoped<AccountDeletionFeed>();
        services.AddScoped<IdentityEventProcessor>();

        var worker = configuration.GetSection(WorkerOptions.SectionName).Get<WorkerOptions>() ?? new WorkerOptions();
        if (worker.Enabled)
        {
            services.AddHostedService<ClaimSyncWorker>();
            services.AddHostedService<MaintenanceWorker>();
            services.AddHostedService<UsageAlertWorker>();
            services.AddHostedService<NotificationEmailWorker>();
            services.AddHostedService<CatalogClaimsWorker>();
            if (billing.Enabled)
                services.AddHostedService<BillingWorker>();

            // New Keycloak users get their account (and claim) from the event log, before any API call.
            var events = configuration.GetSection(IdentityEventOptions.SectionName).Get<IdentityEventOptions>() ?? new IdentityEventOptions();
            if (events.Enabled)
                services.AddHostedService<IdentityEventsWorker>();
        }

        return services;
    }
}

/// <summary>The reservation times must make sense together.</summary>
public sealed class UsageOptionsValidator : IValidateOptions<UsageOptions>
{
    public ValidateOptionsResult Validate(string? name, UsageOptions options)
    {
        var failures = new List<string>();
        if (options.ReservationLifetime <= TimeSpan.Zero || options.ExpirySweepInterval <= TimeSpan.Zero)
            failures.Add("Usage:ReservationLifetime and Usage:ExpirySweepInterval must be positive.");
        if (options.ReservationMaxLifetime < options.ReservationLifetime || options.ReservationMaxLifetime > TimeSpan.FromDays(1))
            failures.Add("Usage:ReservationMaxLifetime must be at least Usage:ReservationLifetime and at most a day.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>Billing needs something to sell: <c>Billing:Provider=stripe</c> requires catalog billing items.</summary>
public sealed class BillingCatalogValidator : IValidateOptions<BillingOptions>
{
    private readonly IOptions<CatalogOptions> _catalog;

    public BillingCatalogValidator(IOptions<CatalogOptions> catalog) => _catalog = catalog;

    public ValidateOptionsResult Validate(string? name, BillingOptions options)
    {
        var catalog = _catalog.Value;
        if (!options.Enabled || catalog.LoadError is not null)
            return ValidateOptionsResult.Success; // the catalog's own validation reports the file
        return catalog.Billing is { Items.Count: > 0 }
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("Billing:Provider=stripe needs Catalog Billing:Items (the plans to sell, by Stripe lookup key).");
    }
}
