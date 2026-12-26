using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Common;
using Accounts.Domain.Accounts;
using Accounts.Domain.Usage;
using Accounts.Domain.Workspaces;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Usage;

/// <summary>
/// Keeps the month's free included usage with the email address, so that deleting an account and signing up again doesn't
/// give it a second time (<see cref="DeletedAccountUsage"/>, saas-design.md 12.5). Off by default, because an operator's
/// privacy policy has to say it. Both methods only change the context; the caller saves.
/// </summary>
public sealed class DeletedAccountUsages
{
    private readonly PrivacyHashes _hashes;
    private readonly IAccountsDbContext _db;
    private readonly IUsagePeriodProvider _periods;
    private readonly ProductCatalog _catalog;
    private readonly UsageOptions _options;

    public DeletedAccountUsages(
        PrivacyHashes hashes, IAccountsDbContext db, IUsagePeriodProvider periods, ProductCatalog catalog, IOptions<UsageOptions> options)
    {
        _hashes = hashes;
        _db = db;
        _periods = periods;
        _catalog = catalog;
        _options = options.Value;
    }

    /// <summary>Remembers what the account used of Free's allowance. Call it before the account's address is erased.</summary>
    public async Task RememberAsync(Account account, string personalWorkspaceId, DateTime now, CancellationToken cancellationToken)
    {
        if (!_options.RememberDeletedAccounts || account.EmailNormalized.Length == 0 ||
            !_catalog.TierDefinitions.TryGetValue(Tiers.Free, out var free))
            return;
        var ledger = await _db.Ledgers.AsNoTracking()
            .FirstOrDefaultAsync(l => l.WorkspaceId == personalWorkspaceId, cancellationToken);
        if (ledger is null)
            return;
        var period = await _periods.GetPeriodAsync(personalWorkspaceId, now, cancellationToken);
        var spent = ledger.PeriodStart < period.Start ? ledger.OveruseAt(period.Start) : ledger.IncludedUsedMicros;
        // Work that is still running is charged after the account is gone.
        var used = Math.Min(free.IncludedPersonalMicros, spent + ledger.ReservedMicros);
        if (used <= 0)
            return;

        var candidates = _hashes.Usage(account.EmailNormalized);
        var month = await CalendarMonthUsagePeriodProvider.MonthOf(now);
        if (await _db.DeletedAccountUsages.FirstOrDefaultAsync(u => candidates.Contains(u.AddressHash), cancellationToken) is { } known)
            known.Remember(used, month.End);
        else
            _db.DeletedAccountUsages.Add(DeletedAccountUsage.Create(candidates[0], used, month.End));
    }

    /// <summary>Starts a new account's month with what an earlier account with its address had used.</summary>
    public async Task CarryAsync(Account account, string personalWorkspaceId, DateTime now, CancellationToken cancellationToken)
    {
        if (!_options.RememberDeletedAccounts || account.EmailNormalized.Length == 0)
            return;
        var candidates = _hashes.Usage(account.EmailNormalized);
        var used = await _db.DeletedAccountUsages.AsNoTracking()
            .Where(u => candidates.Contains(u.AddressHash) && u.ExpiresAt > now)
            .OrderByDescending(u => u.UsedMicros)
            .Select(u => u.UsedMicros)
            .FirstOrDefaultAsync(cancellationToken);
        if (used > 0)
            _db.Ledgers.Add(WorkspaceLedger.Create(personalWorkspaceId, (await CalendarMonthUsagePeriodProvider.MonthOf(now)).Start, used));
    }
}

/// <summary>Deletes what was remembered about deleted accounts once its month has ended. Run with the other pruning.</summary>
public sealed record PruneDeletedAccountUsagesCommand : IRequest<int>;

public sealed class PruneDeletedAccountUsagesCommandHandler(IAccountsDbContext db, TimeProvider time)
    : IRequestHandler<PruneDeletedAccountUsagesCommand, int>
{
    public Task<int> Handle(PruneDeletedAccountUsagesCommand request, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return db.DeletedAccountUsages.Where(u => u.ExpiresAt <= now).ExecuteDeleteAsync(cancellationToken);
    }
}
