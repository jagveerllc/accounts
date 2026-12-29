using Accounts.Application.Abstractions;
using Accounts.Application.Accounts;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Application.ClaimSync;
using Accounts.Application.Moderation;
using Accounts.Domain.Accounts;
using Accounts.Domain.Billing;
using Accounts.Domain.ClaimSync;
using Accounts.Domain.Common;
using Accounts.Domain.Connectors;
using Accounts.Domain.Entitlements;
using Accounts.Domain.Invitations;
using Accounts.Domain.Moderation;
using Accounts.Domain.Profiles;
using Accounts.Domain.Usage;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Persistence;

/// <summary>
/// The control plane's single database context. Every save also enqueues claim syncs (outbox rows in the same
/// transaction) for accounts whose <c>workspaces</c> claim may have changed:
/// <list type="bullet">
/// <item>a membership was added or removed, or its role changed;</item>
/// <item>a workspace was renamed, got a new slug or was deleted (all its members);</item>
/// <item>a caller asked for it with <see cref="EnqueueWorkspaceClaimSyncAsync"/> (entitlement changes).</item>
/// </list>
/// </summary>
public sealed partial class AccountsDbContext : DbContext, IAccountsDbContext
{
    private readonly TimeProvider _time;
    private readonly ClaimSyncSignal? _signal;
    private bool _queuedInTransaction;
    private readonly ProductCatalog? _catalog;
    private readonly bool _billingEnabled;

    public AccountsDbContext(
        DbContextOptions<AccountsDbContext> options, TimeProvider? time = null, ClaimSyncSignal? signal = null,
        ProductCatalog? catalog = null, IOptions<BillingOptions>? billing = null, IOptions<OperatorOptions>? operators = null)
        : base(options)
    {
        _time = time ?? TimeProvider.System;
        _signal = signal;
        _catalog = catalog;
        _billingEnabled = billing?.Value.Enabled ?? true;
        UnlimitedSubjects = operators?.Value.Unlimited ?? [];
    }

    public IReadOnlyCollection<string> UnlimitedSubjects { get; }

    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<CatalogJournalEntry> CatalogJournal => Set<CatalogJournalEntry>();
    public DbSet<StaffDecision> StaffDecisions => Set<StaffDecision>();

    public DbSet<ConnectorGrant> ConnectorGrants => Set<ConnectorGrant>();
    public DbSet<ConnectorRefresh> ConnectorRefreshes => Set<ConnectorRefresh>();

    public DbSet<AccountDeletion> AccountDeletions => Set<AccountDeletion>();

    public DbSet<Workspace> Workspaces => Set<Workspace>();

    public DbSet<WorkspaceMember> Members => Set<WorkspaceMember>();

    public DbSet<WorkspaceAgent> Agents => Set<WorkspaceAgent>();

    public DbSet<Invitation> Invitations => Set<Invitation>();

    public DbSet<InviteLink> InviteLinks => Set<InviteLink>();

    public DbSet<AllowedEmailDomain> AllowedEmailDomains => Set<AllowedEmailDomain>();

    public DbSet<WorkspaceLedger> Ledgers => Set<WorkspaceLedger>();

    public DbSet<DeletedAccountUsage> DeletedAccountUsages => Set<DeletedAccountUsage>();

    public DbSet<UsageReservation> Reservations => Set<UsageReservation>();

    public DbSet<UsageRecord> UsageRecords => Set<UsageRecord>();

    public DbSet<UsageDailyRollup> UsageDailyRollups => Set<UsageDailyRollup>();

    public DbSet<UsageAlert> UsageAlerts => Set<UsageAlert>();

    public DbSet<NotificationPreferences> NotificationPreferences => Set<NotificationPreferences>();

    public DbSet<AccountSetting> AccountSettings => Set<AccountSetting>();

    public DbSet<NotificationEmail> NotificationEmails => Set<NotificationEmail>();

    public DbSet<InvitedAddress> InvitedAddresses => Set<InvitedAddress>();

    public DbSet<WorkspaceActivity> WorkspaceActivities => Set<WorkspaceActivity>();

    public DbSet<CreditGrant> CreditGrants => Set<CreditGrant>();

    public DbSet<ClaimSyncRequest> ClaimSyncRequests => Set<ClaimSyncRequest>();

    public DbSet<IdentityEventCursor> IdentityEventCursors => Set<IdentityEventCursor>();

    public DbSet<IdentityProvisioningRetry> IdentityProvisioningRetries => Set<IdentityProvisioningRetry>();

    public DbSet<WorkspaceBilling> WorkspaceBillings => Set<WorkspaceBilling>();

    public DbSet<OperatorDecision> OperatorDecisions => Set<OperatorDecision>();

    public DbSet<ServingDeadline> ServingDeadlines => Set<ServingDeadline>();

    public DbSet<ServingLossEvent> ServingLossEvents => Set<ServingLossEvent>();

    public DbSet<ProcessedStripeEvent> ProcessedStripeEvents => Set<ProcessedStripeEvent>();

    public DbSet<OnDemandPeriod> OnDemandPeriods => Set<OnDemandPeriod>();

    public DbSet<MeterEventReport> MeterEventReports => Set<MeterEventReport>();

    public DbSet<SystemState> SystemStates => Set<SystemState>();

    public DbSet<DuplicateSubscription> DuplicateSubscriptions => Set<DuplicateSubscription>();

    public DbSet<BillingCustomerUpdate> BillingCustomerUpdates => Set<BillingCustomerUpdate>();

    public DbSet<ProfileClearance> ProfileClearances => Set<ProfileClearance>();

    public DbSet<ReportCase> ReportCases => Set<ReportCase>();

    public DbSet<Report> Reports => Set<Report>();

    public DbSet<ReportImage> ReportImages => Set<ReportImage>();

    public DbSet<ReportDecision> ReportDecisions => Set<ReportDecision>();

    public async Task LockLegacyModerationAsync(CancellationToken ct)
    {
        if (Database.CurrentTransaction == null)
            throw new InvalidOperationException("A cutover requires a transaction.");
        // Same order as SaveAsync: profile feed, report feed, source cases and the mail outbox.
        await LockProfilesAsync(ct);
        await LockFeedAsync<ReportDecision>(ct);
        await LockFeedAsync<ReportCase>(ct);
        await LockFeedAsync<Report>(ct);
        await LockFeedAsync<ReportImage>(ct);
        await LockFeedAsync<ReportAppeal>(ct);
        await LockFeedAsync<NotificationEmail>(ct);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        if (ChangeTracker.Entries<StaffDecision>().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Staff decisions are append-only.");
        if (ChangeTracker.Entries<CatalogJournalEntry>().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Commercial catalog history is append-only.");
        EnqueueNotificationEmails();
        await EnqueueBillingCustomerUpdatesAsync(cancellationToken);
        await EnqueueServingLossesAsync(cancellationToken);
        var revised = await EnqueueClaimSyncsAsync(cancellationToken);
        var closingProfiles = await TrackProfilesAsync(cancellationToken);
        var changedProfiles = ChangeTracker.Entries<ProfileChange>().Where(e => e.State == EntityState.Added)
            .Select(e => e.Entity.ProfileId).Distinct().ToArray();
        var queued = ChangeTracker.Entries<ClaimSyncRequest>().Any(e => e.State == EntityState.Added);
        var deciding = ChangeTracker.Entries<ReportDecision>().Any(e => e.State == EntityState.Added);
        var legacyWrite = deciding || ChangeTracker.Entries<ReportCase>().Any(e =>
            e.State is EntityState.Added or EntityState.Modified) ||
            ChangeTracker.Entries<NotificationEmail>().Any(e => e.State == EntityState.Added &&
                (e.Entity.Kind == NotificationKind.BugReport ||
                 e.Entity.IdempotencyKey?.StartsWith("reports-waiting:", StringComparison.Ordinal) == true));
        var feeds = deciding || ChangeTracker.Entries<IFeedEvent>().Any(e => e.State == EntityState.Added);
        // Soft deletion preserves membership rows, so also revoke those connections (and delete reports) explicitly
        // in the same transaction. Ordinary membership removal is covered by the composite foreign key.
        var closingAccounts = ChangeTracker.Entries<Account>()
            .Where(e => e.State == EntityState.Modified && e.Property(a => a.DeletedAt).IsModified && e.Entity.IsDeleted)
            .Select(e => e.Entity.Id).ToArray();
        var closingWorkspaces = ChangeTracker.Entries<Workspace>()
            .Where(e => e.State == EntityState.Modified && e.Property(w => w.DeletedAt).IsModified && e.Entity.IsDeleted)
            .Select(e => e.Entity.Id).ToArray();
        // A newly provisioned account and its Personal workspace are inserted together.
        // Other joins must be serialized with the final account-deletion plan.
        var joining = ChangeTracker.Entries<WorkspaceMember>().Where(e => e.State == EntityState.Added)
            .Select(e => e.Entity.AccountId)
            .Except(ChangeTracker.Entries<Account>().Where(e => e.State == EntityState.Added).Select(e => e.Entity.Id))
            .Order(StringComparer.Ordinal).ToArray();
        // What must be locked, numbered or revoked in the same transaction as the change it stands for.
        async Task<int> SaveAsync(bool accept, CancellationToken ct)
        {
            foreach (var accountId in joining)
                await LockLiveAccountAsync(accountId, ct);
            // Before any row of a workspace: whoever has one of those may wait for this lock.
            if (changedProfiles.Length > 0)
                await LockProfilesAsync(ct);
            await ReviseAsync(revised, ct);
            await AssignServingLossIdsAsync(ct);
            await AssignFeedIdsAsync<AccountDeletion>(ct);
            if (deciding)
                await LockFeedAsync<ReportDecision>(ct);
            if (legacyWrite)
            {
                // A replica already serving requests at retirement must not resume writing after the
                // exclusive source lock is released. Keep concurrent ordinary writers compatible.
                if (Database.IsNpgsql())
                    await Database.ExecuteSqlRawAsync("LOCK TABLE \"ReportCases\" IN ROW EXCLUSIVE MODE", ct);
                if (await StaffDecisions.AnyAsync(d => d.Resource == LegacyCutover.Resource, ct))
                    throw DomainException.Forbidden("administration-denied", "Reporting and appeals have moved to Support.");
            }
            if (closingAccounts.Length > 0)
            {
                if (Database.IsNpgsql())
                {
                    // Erase the free-text application and short-lived quotes. Retain attestation
                    // receipts only with an existing seller relationship or order history.
                    await Database.ExecuteSqlInterpolatedAsync($"""
                        DELETE FROM market_quotes WHERE subject IN
                          (SELECT "Sub" FROM "Accounts" WHERE "Id"=ANY({closingAccounts}));
                        DELETE FROM market_seller_applications WHERE account_id=ANY({closingAccounts});
                        DELETE FROM market_seller_consents c WHERE c.account_id=ANY({closingAccounts})
                          AND NOT EXISTS(SELECT FROM market_sellers WHERE owner_id=c.account_id)
                          AND NOT EXISTS(SELECT FROM market_orders WHERE seller=c.account_id);
                        UPDATE market_support_cases s SET message='Removed with the account.',revision=s.revision+1,updated_at=now()
                          FROM market_orders o WHERE o.id=s.order_id AND o.buyer=ANY({closingAccounts}) AND s.buyer_details;
                        UPDATE market_support_history h SET message='Removed with the account.'
                          FROM market_orders o WHERE o.id=h.order_id AND o.buyer=ANY({closingAccounts}) AND h.buyer_details;
                        """,ct);
                }
                await ConnectorGrants.Where(g => closingAccounts.Contains(g.AccountId)).ExecuteDeleteAsync(ct);
                await AccountSettings.Where(s => closingAccounts.Contains(s.AccountId)).ExecuteDeleteAsync(ct);
                await ProfileClearances.Where(c => closingAccounts.Contains(c.ModeratorAccountId!))
                    .ExecuteUpdateAsync(set => set.SetProperty(c => c.ModeratorAccountId, (string?)null), ct);
                await Reports.Where(r => closingAccounts.Contains(r.ReporterAccountId)).ExecuteDeleteAsync(ct);
            }
            if (closingWorkspaces.Length > 0)
            {
                await ConnectorGrants.Where(g => closingWorkspaces.Contains(g.WorkspaceId)).ExecuteDeleteAsync(ct);
                // With their reports, pictures, decisions and appeals. The apps erase the items themselves.
                await ReportCases.Where(c => closingWorkspaces.Contains(c.AuthorWorkspaceId)).ExecuteDeleteAsync(ct);
            }
            if (closingProfiles.Length > 0)
                await DeleteProfilesAsync(closingProfiles, ct);
            var saved = await base.SaveChangesAsync(accept, ct);
            if (changedProfiles.Length > 0)
                await DropEarlierChangesAsync(changedProfiles, ct);
            return saved;
        }
        int result;
        if (Database.CurrentTransaction is not null ||
            revised.Count == 0 && !feeds && !legacyWrite && closingAccounts.Length == 0 && closingWorkspaces.Length == 0 && joining.Length == 0 &&
            changedProfiles.Length == 0)
        {
            result = await SaveAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
        else
        {
            result = await Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
            {
                await using var transaction = await Database.BeginTransactionAsync(ct);
                var saved = await SaveAsync(accept: false, ct);
                await transaction.CommitAsync(ct);
                return saved;
            }, cancellationToken);
            if (acceptAllChangesOnSuccess)
                ChangeTracker.AcceptAllChanges();
        }
        _workspacesToSync.Clear();
        if (queued && Database.CurrentTransaction is not null)
            _queuedInTransaction = true;
        else if (queued)
            _signal?.Wake();
        return result;
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess) =>
        throw new NotSupportedException("Use SaveChangesAsync, which also enqueues claim syncs.");

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // Every timestamp is UTC: written as UTC, read back with Kind=Utc (PostgreSQL timestamptz).
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<UtcDateTimeConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AccountsDbContext).Assembly);
}
