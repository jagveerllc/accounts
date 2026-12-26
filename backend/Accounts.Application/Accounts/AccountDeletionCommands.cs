using Accounts.Application.Abstractions;
using Accounts.Application.Billing;
using Accounts.Application.Common;
using Accounts.Application.Profiles;
using Accounts.Application.Usage;
using Accounts.Application.Workspaces;
using Accounts.Domain.Accounts;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Accounts;

/// <summary>A workspace that deleting the account deletes or leaves.</summary>
/// <param name="CreditUsd">Prepaid credit the workspace still has (deleted workspaces only; it is forfeited), or null.</param>
public sealed record AccountDeletionWorkspaceDto(
    string Id, string Slug, string Name, WorkspaceKind Kind, WorkspaceRole Role, string? CreditUsd);

/// <summary>Something that has to change before the account can be deleted.</summary>
/// <param name="Code"><c>sole-owner</c>, <c>subscription-active</c> or <c>marketplace-membership</c>.</param>
public sealed record AccountDeletionBlockerDto(
    string Code, string WorkspaceId, string WorkspaceSlug, string WorkspaceName, string Message);

/// <summary>
/// What deleting the account would do now (saas-design.md 12.16): the workspaces deleted with it and the Teams it
/// leaves, what blocks it, whether the person has to sign in again first, and the text to type to confirm.
/// </summary>
public sealed record AccountDeletionPreviewDto(
    bool CanDelete,
    bool RecentSignInRequired,
    string Confirmation,
    IReadOnlyList<AccountDeletionWorkspaceDto> Deleted,
    IReadOnlyList<AccountDeletionWorkspaceDto> Left,
    IReadOnlyList<AccountDeletionBlockerDto> Blockers);

/// <summary>What deleting the signed-in account would do. <paramref name="AuthTime"/> is the token's <c>auth_time</c>.</summary>
public sealed record GetAccountDeletionQuery(string AccountId, DateTimeOffset? AuthTime) : IRequest<AccountDeletionPreviewDto>;

/// <summary>
/// Deletes the signed-in account (saas-design.md 12.16), all at once and for good: its Personal workspace and the
/// Teams where it is the only person are deleted, it leaves every other Team, its profile is cleared, and one entry
/// in the account-deletion feed tells the products to erase the person's data and the worker to delete the identity
/// provider's user. Needs a sign-in within <see cref="AccountDeletionRules.RecentSignIn"/> and
/// <paramref name="Confirmation"/> equal to the preview's <c>confirmation</c>.
/// </summary>
public sealed record DeleteAccountCommand(string AccountId, string Confirmation, DateTimeOffset? AuthTime) : IRequest;

public sealed class DeleteAccountCommandValidator : AbstractValidator<DeleteAccountCommand>
{
    public DeleteAccountCommandValidator() => RuleFor(c => c.Confirmation).NotNull().MaximumLength(Account.EmailMaxLength);
}

public static class AccountDeletionRules
{
    /// <summary>How recent the sign-in behind the token must be to delete the account.</summary>
    public static readonly TimeSpan RecentSignIn = TimeSpan.FromMinutes(15);

    /// <summary>What an account without an email types to confirm.</summary>
    public const string FallbackConfirmation = "delete my account";

    public static string Confirmation(Account account) =>
        string.IsNullOrWhiteSpace(account.Email) ? FallbackConfirmation : account.Email;

    public static bool Confirms(Account account, string? typed) =>
        string.Equals((typed ?? string.Empty).Trim(), Confirmation(account), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the sign-in is older than <see cref="RecentSignIn"/> (or unknown). A sign-in time a little in the
    /// future (clock skew) counts as recent.
    /// </summary>
    public static bool NeedsRecentSignIn(DateTimeOffset? authTime, DateTimeOffset now) =>
        authTime is not { } at || now - at > RecentSignIn || at - now > TimeSpan.FromMinutes(1);
}

/// <summary>
/// The account's workspaces (tracked, with members and agents) and what its deletion does to each: the plan the
/// preview shows and the command carries out, computed from the same state.
/// </summary>
internal sealed record AccountDeletionPlan(
    Account Account,
    IReadOnlyList<(Workspace Workspace, AccountDeletionEffect Effect)> Workspaces,
    IReadOnlyList<AccountDeletionBlockerDto> Blockers,
    IReadOnlyDictionary<string, long> CreditMicros)
{
    public static async Task<AccountDeletionPlan> LoadAsync(
        IAccountsDbContext db, string accountId, CancellationToken cancellationToken)
    {
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == accountId && a.DeletedAt == null, cancellationToken)
            ?? throw DomainException.NotFound("account-not-found", "Account not found.");
        var workspaces = await db.Workspaces
            .Include(w => w.Members)
            .Where(w => w.DeletedAt == null && w.Members.Any(m => m.AccountId == accountId))
            .ToListAsync(cancellationToken);
        var ordered = WorkspaceDto.InClaimOrder(workspaces, w => w.Kind, w => w.Name, w => w.Id)
            .Select(w => (Workspace: w, Effect: w.EffectOfDeletingAccount(accountId)))
            .ToList();

        var deleted = ordered.Where(w => w.Effect == AccountDeletionEffect.Delete).Select(w => w.Workspace.Id).ToList();
        var subscribed = await db.WorkspaceBillings.AsNoTracking()
            .Where(b => deleted.Contains(b.WorkspaceId) && b.StripeSubscriptionId != null && !b.CancelAtPeriodEnd)
            .Select(b => new { b.WorkspaceId, b.Status })
            .ToListAsync(cancellationToken);
        var live = subscribed.Where(b => b.Status.IsLive()).Select(b => b.WorkspaceId).ToHashSet(StringComparer.Ordinal);
        var credit = await db.Ledgers.AsNoTracking()
            .Where(l => deleted.Contains(l.WorkspaceId) && l.CreditMicros > 0)
            .ToDictionaryAsync(l => l.WorkspaceId, l => l.CreditMicros, cancellationToken);

        var blockers = new List<AccountDeletionBlockerDto>();
        foreach (var (workspace, effect) in ordered)
        {
            if (effect == AccountDeletionEffect.SoleOwner)
                blockers.Add(new AccountDeletionBlockerDto("sole-owner", workspace.Id, workspace.Slug, workspace.Name,
                    $"You're the only Owner of {workspace.Name}. Make someone else an Owner, or delete the team, first."));
            else if (effect == AccountDeletionEffect.Delete && live.Contains(workspace.Id))
                blockers.Add(new AccountDeletionBlockerDto("subscription-active", workspace.Id, workspace.Slug, workspace.Name,
                    workspace.IsPersonal
                        ? "Your Personal workspace has a subscription. Cancel it on its Billing page first."
                        : $"{workspace.Name} has a subscription. Cancel it on its Billing page first."));
        }
        if (await db.HasOpenCreatorMembershipAsync(accountId, cancellationToken))
            blockers.Add(new AccountDeletionBlockerDto("marketplace-membership", "", "", "",
                "You have a creator membership, open checkout or unsettled payment. Cancel any memberships you bought and wait for them to end. " +
                "If you are the creator or need help closing a checkout, contact support."));
        return new AccountDeletionPlan(account, ordered, blockers, credit);
    }

    public AccountDeletionWorkspaceDto Describe(Workspace workspace, AccountDeletionEffect effect) => new(
        workspace.Id, workspace.Slug, workspace.Name, workspace.Kind, workspace.RequireMember(Account.Id).Role,
        effect == AccountDeletionEffect.Delete && CreditMicros.TryGetValue(workspace.Id, out var micros)
            ? Money.FormatUsd(micros)
            : null);
}

public sealed class AccountDeletionHandlers :
    IRequestHandler<GetAccountDeletionQuery, AccountDeletionPreviewDto>,
    IRequestHandler<DeleteAccountCommand>
{
    private readonly IAccountsDbContext _db;
    private readonly OpenCheckouts _checkouts;
    private readonly Handles _handles;
    private readonly DeletedAccountUsages _usages;
    private readonly TimeProvider _time;

    public AccountDeletionHandlers(
        IAccountsDbContext db, OpenCheckouts checkouts, Handles handles, DeletedAccountUsages usages, TimeProvider time)
    {
        _db = db;
        _checkouts = checkouts;
        _handles = handles;
        _usages = usages;
        _time = time;
    }

    public async Task<AccountDeletionPreviewDto> Handle(GetAccountDeletionQuery request, CancellationToken cancellationToken)
    {
        var plan = await AccountDeletionPlan.LoadAsync(_db, request.AccountId, cancellationToken);
        _db.ClearChanges();
        var recent = AccountDeletionRules.NeedsRecentSignIn(request.AuthTime, _time.GetUtcNow());
        return new AccountDeletionPreviewDto(
            plan.Blockers.Count == 0,
            recent,
            AccountDeletionRules.Confirmation(plan.Account),
            plan.Workspaces.Where(w => w.Effect == AccountDeletionEffect.Delete).Select(w => plan.Describe(w.Workspace, w.Effect)).ToList(),
            plan.Workspaces.Where(w => w.Effect == AccountDeletionEffect.Leave).Select(w => plan.Describe(w.Workspace, w.Effect)).ToList(),
            plan.Blockers);
    }

    /// <summary>
    /// First closes the open checkouts of the workspaces it deletes (<see cref="OpenCheckouts"/>), then deletes in one
    /// transaction. Every workspace it changes gets a new <see cref="Workspace.Version"/>, so a concurrent change to any
    /// of them (another Owner leaving, a member joining) makes the save fail and the whole plan is made again. A
    /// subscription or credit pack bought for a deleted workspace after all (a checkout started in between) is refunded
    /// by the webhook.
    /// </summary>
    public async Task Handle(DeleteAccountCommand request, CancellationToken cancellationToken)
    {
        var first = await CheckedPlanAsync(request, cancellationToken);
        var deleting = first.Workspaces.Where(w => w.Effect == AccountDeletionEffect.Delete).Select(w => w.Workspace.Id).ToList();
        _db.ClearChanges();
        foreach (var workspaceId in deleting)
            await _checkouts.CloseAsync(workspaceId, cancellationToken);
        _db.ClearChanges();

        await _db.RetryOnConflictAsync(_ => _db.InTransactionAsync(async ct =>
        {
            // A newly joined or created Team wasn't in the preview, so its version can't guard us.
            // Lock before recomputing. A concurrent join either made this plan or will see the tombstone.
            _db.ClearChanges();
            await _db.LockLiveAccountAsync(request.AccountId, ct);
            var plan = await CheckedPlanAsync(request, ct);
            var now = _time.GetUtcNow().UtcDateTime;
            foreach (var (workspace, effect) in plan.Workspaces)
            {
                if (effect == AccountDeletionEffect.Delete)
                {
                    workspace.DeleteWithAccount(plan.Account.Id, now);
                    await Joining.TeamJoining.CloseAsync(_db, workspace.Id, now, ct);
                    if (workspace.IsPersonal)
                    {
                        await _handles.ForgetAsync(workspace.Id, ct);
                        await _usages.RememberAsync(plan.Account, workspace.Id, now, ct);
                    }
                }
                else
                    workspace.Leave(plan.Account.Id, now);
            }
            plan.Account.MarkDeleted(now);
            // The tombstone keeps nothing but its ID and subject (saving queues the email to its former address).
            if (await _db.NotificationPreferences.FirstOrDefaultAsync(p => p.AccountId == plan.Account.Id, ct)
                is { } preferences)
                _db.NotificationPreferences.Remove(preferences);
            _db.NotificationEmails.RemoveRange(await _db.NotificationEmails
                .Where(e => e.AccountId == plan.Account.Id && e.Product != null).ToListAsync(ct));
            _db.AccountDeletions.Add(AccountDeletion.For(plan.Account, now));
            await _db.SaveChangesAsync(ct);
            return true;
        }, cancellationToken), cancellationToken);
    }

    private async Task<AccountDeletionPlan> CheckedPlanAsync(DeleteAccountCommand request, CancellationToken cancellationToken)
    {
        var plan = await AccountDeletionPlan.LoadAsync(_db, request.AccountId, cancellationToken);
        if (AccountDeletionRules.NeedsRecentSignIn(request.AuthTime, _time.GetUtcNow()))
            throw DomainException.Forbidden("recent-sign-in-required",
                "Sign in again to delete your account: it needs a sign-in from the last 15 minutes.");
        if (!AccountDeletionRules.Confirms(plan.Account, request.Confirmation))
            throw DomainException.Invalid("confirmation-mismatch",
                $"Type {AccountDeletionRules.Confirmation(plan.Account)} to confirm.");
        if (plan.Blockers.Count > 0)
            throw DomainException.Conflict("account-deletion-blocked", plan.Blockers[0].Message);
        return plan;
    }
}
