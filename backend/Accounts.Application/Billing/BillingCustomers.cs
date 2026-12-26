using Accounts.Application.Abstractions;
using Accounts.Domain.Billing;
using Accounts.Domain.Workspaces;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Billing;

/// <summary>
/// Keeps each workspace's Stripe customer in step with the workspace (billing worker): applies the queued
/// <see cref="BillingCustomerUpdate"/>s. The billing name is the Team's name (the person's name for a Personal
/// workspace); the billing email, where invoices and receipts go, is an Owner's: the one the change is about while
/// they are still an Owner (a new email), else the longest-serving Owner (after a transfer, or when the Owner left).
/// A value is only replaced while Stripe still has the old one, so what the customer entered in Checkout or the
/// customer portal stays. A failure is retried with backoff.
/// </summary>
/// <returns>How many customers were updated.</returns>
public sealed record SyncBillingCustomersCommand(int BatchSize = 50) : IRequest<int>;

public sealed class SyncBillingCustomersCommandHandler : IRequestHandler<SyncBillingCustomersCommand, int>
{
    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly BillingOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<SyncBillingCustomersCommandHandler> _logger;

    public SyncBillingCustomersCommandHandler(
        IAccountsDbContext db, IBillingGateway gateway, IOptions<BillingOptions> options, TimeProvider time,
        ILogger<SyncBillingCustomersCommandHandler> logger)
    {
        _db = db;
        _gateway = gateway;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<int> Handle(SyncBillingCustomersCommand request, CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return 0;
        var now = _time.GetUtcNow().UtcDateTime;
        var due = await _db.BillingCustomerUpdates
            .Where(u => u.NextAttemptAt <= now)
            .OrderBy(u => u.Id)
            .Take(request.BatchSize)
            .ToListAsync(cancellationToken);
        var updated = 0;
        // Each update compares Stripe with its own old value and sets today's value, so their order doesn't matter.
        foreach (var update in due)
        {
            try
            {
                if (await ApplyAsync(update, cancellationToken))
                    updated++;
                _db.BillingCustomerUpdates.Remove(update);
            }
            catch (BillingProviderException ex)
            {
                update.RecordFailure(ex.Message, now + BillingRetry.Backoff(update.Attempts + 1));
                _logger.LogWarning("The Stripe customer of workspace {WorkspaceId} isn't updated yet (attempt {Attempt}): {Error}",
                    update.WorkspaceId, update.Attempts, ex.Message);
            }
            await _db.SaveChangesAsync(cancellationToken);
        }
        return updated;
    }

    /// <returns>True when the customer was changed.</returns>
    private async Task<bool> ApplyAsync(BillingCustomerUpdate update, CancellationToken cancellationToken)
    {
        var workspace = await _db.Workspaces.AsNoTracking().Include(w => w.Members)
            .FirstOrDefaultAsync(w => w.Id == update.WorkspaceId && w.DeletedAt == null, cancellationToken);
        var customerId = await _db.WorkspaceBillings.AsNoTracking().Where(b => b.WorkspaceId == update.WorkspaceId)
            .Select(b => b.StripeCustomerId).FirstOrDefaultAsync(cancellationToken);
        if (workspace is null || customerId is null)
            return false;
        var desired = update.Field == BillingCustomerField.Name
            ? await BillingNameAsync(workspace, cancellationToken)
            : await BillingEmailAsync(workspace, update.AccountId, cancellationToken);
        if (string.IsNullOrWhiteSpace(desired))
            return false;

        var customer = await _gateway.GetCustomerAsync(customerId, cancellationToken);
        if (customer is null || customer.Deleted)
            return false;
        var comparison = update.Field == BillingCustomerField.Email ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var current = update.Field == BillingCustomerField.Name ? customer.Name : customer.Email;
        if (!string.Equals(current?.Trim(), update.From, comparison) || string.Equals(current?.Trim(), desired, comparison))
            return false; // set by the customer, or already right

        if (update.Field == BillingCustomerField.Name)
            await _gateway.UpdateCustomerAsync(customerId, desired, null, cancellationToken);
        else
            await _gateway.UpdateCustomerAsync(customerId, null, desired, cancellationToken);
        _logger.LogInformation("Workspace {WorkspaceId}: the Stripe customer's billing {Field} follows the workspace",
            workspace.Id, update.Field.ToString().ToLowerInvariant());
        return true;
    }

    /// <summary>A Team's name, or the person's name for a Personal workspace (as the customer was created).</summary>
    private async Task<string?> BillingNameAsync(Workspace workspace, CancellationToken cancellationToken)
    {
        if (workspace.Kind == WorkspaceKind.Team)
            return workspace.Name;
        var owner = workspace.Members.FirstOrDefault(m => m.Role == WorkspaceRole.Owner)?.AccountId;
        return await _db.Accounts.AsNoTracking().Where(a => a.Id == owner && a.DeletedAt == null)
            .Select(a => a.Name).FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The email of <paramref name="accountId"/> while they are an Owner, else of the longest-serving Owner with an email.
    /// </summary>
    private async Task<string?> BillingEmailAsync(Workspace workspace, string? accountId, CancellationToken cancellationToken)
    {
        var owners = workspace.Members.Where(m => m.Role == WorkspaceRole.Owner)
            .OrderBy(m => m.AccountId == accountId ? 0 : 1).ThenBy(m => m.JoinedAt).ThenBy(m => m.AccountId, StringComparer.Ordinal)
            .Select(m => m.AccountId)
            .ToList();
        var emails = await _db.Accounts.AsNoTracking()
            .Where(a => owners.Contains(a.Id) && a.DeletedAt == null && a.Email != "")
            .Select(a => new { a.Id, a.Email })
            .ToDictionaryAsync(a => a.Id, a => a.Email, cancellationToken);
        return owners.Select(emails.GetValueOrDefault).FirstOrDefault(e => e is not null);
    }
}
