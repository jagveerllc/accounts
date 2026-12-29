using Accounts.Application.Usage;
using Accounts.Domain.Accounts;
using Accounts.Domain.Billing;
using Accounts.Domain.Connectors;
using Accounts.Domain.Entitlements;
using Accounts.Domain.ClaimSync;
using Accounts.Domain.Invitations;
using Accounts.Domain.Moderation;
using Accounts.Domain.Profiles;
using Accounts.Domain.Usage;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Abstractions;

/// <summary>
/// The control plane's database, as handlers see it. Saving also enqueues claim syncs for every account whose
/// memberships, roles or workspace names changed (see the Infrastructure implementation).
/// </summary>
public interface IAccountsDbContext
{
    DbSet<Account> Accounts { get; }

    DbSet<CatalogJournalEntry> CatalogJournal { get; }
    DbSet<StaffDecision> StaffDecisions { get; }

    DbSet<ConnectorGrant> ConnectorGrants { get; }
    DbSet<ConnectorRefresh> ConnectorRefreshes { get; }

    /// <summary>Deleted accounts: the account-deletion feed and the identity provider deletion outbox.</summary>
    DbSet<AccountDeletion> AccountDeletions { get; }

    DbSet<Workspace> Workspaces { get; }

    DbSet<WorkspaceMember> Members { get; }

    /// <summary>The products' agents in Teams. Loading a <see cref="Workspace"/> always includes them.</summary>
    DbSet<WorkspaceAgent> Agents { get; }

    DbSet<Invitation> Invitations { get; }

    /// <summary>Links anyone can use to join a Team (saas-design.md 12.4, "Joining a Team").</summary>
    DbSet<InviteLink> InviteLinks { get; }

    /// <summary>Email domains whose verified addresses may join a Team as Members.</summary>
    DbSet<AllowedEmailDomain> AllowedEmailDomains { get; }

    DbSet<WorkspaceLedger> Ledgers { get; }
    DbSet<DeletedAccountUsage> DeletedAccountUsages { get; }

    DbSet<UsageReservation> Reservations { get; }

    DbSet<UsageRecord> UsageRecords { get; }

    DbSet<UsageDailyRollup> UsageDailyRollups { get; }

    DbSet<UsageAlert> UsageAlerts { get; }

    /// <summary>People's notification preferences; an account without a row has the defaults.</summary>
    DbSet<NotificationPreferences> NotificationPreferences { get; }

    /// <summary>What people decided for themselves in the apps; without a row, an app's default applies.</summary>
    DbSet<AccountSetting> AccountSettings { get; }

    /// <summary>
    /// The membership and security email outbox. Saving adds rows by itself for the changes they report (activity
    /// entries, accepted invitations, deleted accounts); handlers don't add them.
    /// </summary>
    DbSet<NotificationEmail> NotificationEmails { get; }

    /// <summary>Hashes of invited addresses: how often they were written to, and which want no invitations.</summary>
    DbSet<InvitedAddress> InvitedAddresses { get; }

    DbSet<WorkspaceActivity> WorkspaceActivities { get; }

    DbSet<CreditGrant> CreditGrants { get; }

    DbSet<ClaimSyncRequest> ClaimSyncRequests { get; }

    DbSet<IdentityEventCursor> IdentityEventCursors { get; }

    DbSet<IdentityProvisioningRetry> IdentityProvisioningRetries { get; }

    DbSet<WorkspaceBilling> WorkspaceBillings { get; }

    DbSet<OperatorDecision> OperatorDecisions { get; }

    /// <summary>The people whose own workspaces have no limits (<c>Operator:Unlimited</c>).</summary>
    IReadOnlyCollection<string> UnlimitedSubjects { get; }

    void AddServingLoss(ServingLossEvent loss);

    DbSet<ServingDeadline> ServingDeadlines { get; }
    DbSet<ServingLossEvent> ServingLossEvents { get; }

    DbSet<ProcessedStripeEvent> ProcessedStripeEvents { get; }

    DbSet<OnDemandPeriod> OnDemandPeriods { get; }

    DbSet<MeterEventReport> MeterEventReports { get; }

    DbSet<SystemState> SystemStates { get; }

    DbSet<DuplicateSubscription> DuplicateSubscriptions { get; }

    DbSet<BillingCustomerUpdate> BillingCustomerUpdates { get; }

    /// <summary>
    /// The items people reported in the apps (saas-design.md 12.18). Deleting an account or a Team deletes the cases about
    /// its items in the same save, and an account's own reports.
    /// </summary>
    DbSet<ProfileClearance> ProfileClearances { get; }

    DbSet<ReportCase> ReportCases { get; }

    DbSet<Report> Reports { get; }

    DbSet<ReportImage> ReportImages { get; }

    DbSet<ReportDecision> ReportDecisions { get; }

    /// <summary>
    /// What everyone may know about people, Teams and agents (saas-design.md 12.19). Saving a new workspace or agent adds its
    /// profile, and deleting one deletes it with its picture, follows and blocks.
    /// </summary>
    DbSet<Profile> Profiles { get; }

    DbSet<ProfilePicture> ProfilePictures { get; }

    DbSet<TakenHandle> Handles { get; }

    DbSet<ProfileRelation> ProfileRelations { get; }

    DbSet<ProfileReader> ProfileReaders { get; }

    /// <summary>What the apps have to look at again. Saving a change of a profile, a follow or a block adds to it.</summary>
    DbSet<ProfileChange> ProfileChanges { get; }

    DbSet<ProfileRestriction> ProfileRestrictions { get; }

    DbSet<ProfileRestrictionCursor> ProfileRestrictionCursors { get; }

    /// <summary>Reserve a position on the direct enforcement feed while holding the profile and report locks.</summary>
    Task<long> NextRestrictionIdAsync(CancellationToken ct);

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="work"/> in a transaction that holds a row lock on the workspace's ledger (created first
    /// when missing). Resolves the time and usage period after acquiring the lock, then rolls the ledger forward.
    /// Concurrent ledger operations on one workspace wait for each other. <paramref name="work"/> must read everything it decides on itself
    /// (it may run again after a transient failure) and save its changes.
    /// </summary>
    Task<T> WithLockedLedgerAsync<T>(
        string workspaceId, IUsagePeriodProvider periods,
        Func<WorkspaceLedger, UsagePeriod, DateTime, Task<T>> work, CancellationToken cancellationToken);

    /// <summary>
    /// Runs <paramref name="work"/> in a transaction holding a row lock on the workspace's billing row (created first
    /// when missing), so Stripe webhooks and plan changes for one workspace run one at a time and each reads Stripe
    /// after the previous one finished: the newest subscription state is always the one saved. <paramref name="work"/>
    /// must save its changes.
    /// </summary>
    Task<T> WithLockedBillingAsync<T>(string workspaceId, Func<WorkspaceBilling, Task<T>> work, CancellationToken cancellationToken);

    /// <summary>
    /// Runs <paramref name="work"/> in one database transaction (retried as a whole on transient failures). Bulk SQL
    /// updates and saved changes inside it commit together.
    /// </summary>
    Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken);

    /// <summary>
    /// Until the transaction commits, nobody else deletes this account or changes how many workspaces and Teams it has.
    /// False when it is deleted. Take it before reading what the change decides on.
    /// </summary>
    Task<bool> LockAccountAsync(string accountId, CancellationToken cancellationToken);

    /// <summary><see cref="LockAccountAsync"/> for the person who asks: refuses with <c>account-deleted</c>, which signs them out.</summary>
    Task LockLiveAccountAsync(string accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Keeps everyone else from changing a profile, a follow or a block until the transaction commits, for a decision about
    /// two of them. Take it before anything else is saved.
    /// </summary>
    Task LockProfilesAsync(CancellationToken cancellationToken);

    /// <summary>Excludes changes to local reports and pending mail while verifying withdrawal of the inbox.</summary>
    Task LockLegacyModerationAsync(CancellationToken cancellationToken);

    /// <summary>Includes both sides of a recurring order, from checkout initiation until confirmed closure.</summary>
    Task<bool> HasOpenCreatorMembershipAsync(string accountId, CancellationToken cancellationToken);

    /// <summary>Forgets every tracked entity, so a retried operation starts from fresh database state.</summary>
    void ClearChanges();

    /// <summary>
    /// Enqueues a claim sync for every member of <paramref name="workspaceId"/>, for changes the context can't
    /// see itself (entitlements from a subscription). Saved with the next <see cref="SaveChangesAsync"/>.
    /// </summary>
    Task EnqueueWorkspaceClaimSyncAsync(string workspaceId, CancellationToken cancellationToken = default);
}
