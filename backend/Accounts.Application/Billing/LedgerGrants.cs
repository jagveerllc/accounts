using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Application.Usage;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Billing;

/// <summary>
/// Brings a workspace's included-usage grant up to date right after its plan changed (under the ledger lock), so an
/// increase is prorated from the moment it was paid for. Ledger operations do the same lazily, so a missed refresh
/// only grants a little less.
/// </summary>
public sealed class LedgerGrants
{
    private readonly IAccountsDbContext _db;
    private readonly EntitlementService _entitlements;
    private readonly IUsagePeriodProvider _periods;

    public LedgerGrants(IAccountsDbContext db, EntitlementService entitlements, IUsagePeriodProvider periods)
    {
        _db = db;
        _entitlements = entitlements;
        _periods = periods;
    }

    public async Task RefreshAsync(string workspaceId, CancellationToken cancellationToken)
    {
        await _db.RetryOnConflictAsync(_ => _db.WithLockedLedgerAsync(workspaceId, _periods, async (ledger, period, now) =>
        {
            var workspace = await _db.Workspaces.AsNoTracking().Include(w => w.Members)
                .FirstOrDefaultAsync(w => w.Id == workspaceId, cancellationToken) ?? throw Workspace.NotFound();
            var entitlements = await _entitlements.ForAsync(workspace, cancellationToken);
            ledger.ApplyGrant(entitlements.Included, period.Start, period.End, now);
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken), cancellationToken);
    }
}
