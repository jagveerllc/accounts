using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Workspaces;
using Accounts.Domain.Common;
using Accounts.Domain.Usage;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Accounts.Application.Usage;

/// <summary>Releases the holds of reservations past their expiry. Run by the background worker.</summary>
/// <returns>How many reservations expired.</returns>
public sealed record ExpireReservationsCommand(int BatchSize = 100) : IRequest<int>;

public sealed class ExpireReservationsCommandHandler : IRequestHandler<ExpireReservationsCommand, int>
{
    private readonly IAccountsDbContext _db;
    private readonly IUsagePeriodProvider _periods;
    private readonly TimeProvider _time;
    private readonly ILogger<ExpireReservationsCommandHandler> _logger;

    public ExpireReservationsCommandHandler(
        IAccountsDbContext db, IUsagePeriodProvider periods, TimeProvider time, ILogger<ExpireReservationsCommandHandler> logger)
    {
        _db = db;
        _periods = periods;
        _time = time;
        _logger = logger;
    }

    public async Task<int> Handle(ExpireReservationsCommand request, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var due = await _db.Reservations.AsNoTracking()
            .Where(r => r.Status == ReservationStatus.Active && r.ExpiresAt <= now)
            .OrderBy(r => r.ExpiresAt)
            .Select(r => new { r.Id, r.WorkspaceId })
            .Take(request.BatchSize)
            .ToListAsync(cancellationToken);

        var expired = 0;
        foreach (var (id, workspaceId) in due.Select(r => (r.Id, r.WorkspaceId)))
        {
            try
            {
                if (await ExpireAsync(id, workspaceId, cancellationToken))
                    expired++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Could not release reservation {ReservationId} of workspace {WorkspaceId}; retrying next round", id, workspaceId);
            }
            _db.ClearChanges();
        }
        return expired;
    }

    private Task<bool> ExpireAsync(string id, string workspaceId, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(_ => _db.WithLockedLedgerAsync(workspaceId, _periods, async (ledger, _, at) =>
        {
            var reservation = await _db.Reservations.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
            // The batch was read without the lock. A concurrent extension can have finished
            // while we waited, just like a commit or release.
            if (reservation is not { Status: ReservationStatus.Active } || reservation.ExpiresAt > at)
                return false;
            ledger.ReleaseHold(reservation.HoldMicros);
            reservation.MarkExpired(at);
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken), cancellationToken);
}

/// <summary>
/// Deletes reservations that ended (committed, released or expired) more than <see cref="Retention"/> ago, at most
/// <see cref="BatchSize"/> per call. Their usage records stay: they are the ledger's history, and a record keeps its
/// reservation's ID. A product never retries a reservation that old, so its idempotency key isn't needed any more.
/// Run by the reservation expiry worker.
/// </summary>
/// <returns>How many reservations were deleted.</returns>
public sealed record PruneReservationsCommand(int BatchSize = 1000) : IRequest<int>
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);
}

public sealed class PruneReservationsCommandHandler : IRequestHandler<PruneReservationsCommand, int>
{
    private readonly IAccountsDbContext _db;
    private readonly TimeProvider _time;

    public PruneReservationsCommandHandler(IAccountsDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task<int> Handle(PruneReservationsCommand request, CancellationToken cancellationToken)
    {
        // Ended reservations expire within Usage:ReservationMaxLifetime of their creation, so ExpiresAt (indexed with
        // Status) bounds when they ended.
        var cutoff = _time.GetUtcNow().UtcDateTime - PruneReservationsCommand.Retention;
        var due = await _db.Reservations.AsNoTracking()
            .Where(r => r.Status != ReservationStatus.Active && r.ExpiresAt < cutoff)
            .OrderBy(r => r.ExpiresAt)
            .Select(r => r.Id)
            .Take(request.BatchSize)
            .ToListAsync(cancellationToken);
        if (due.Count == 0)
            return 0;
        return await _db.Reservations.Where(r => due.Contains(r.Id)).ExecuteDeleteAsync(cancellationToken);
    }
}

/// <summary>
/// Adds credit to a workspace without payment. Only mapped when <c>App:Environment</c> is <c>Development</c>
/// (testing the usage pool before purchases exist). Owners only.
/// </summary>
public sealed record GrantCreditCommand(string AccountId, string WorkspaceRef, decimal AmountUsd, string? Reason)
    : IRequest<string>;

public sealed class GrantCreditCommandValidator : AbstractValidator<GrantCreditCommand>
{
    public GrantCreditCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.AmountUsd).GreaterThan(0).LessThanOrEqualTo(10_000);
        RuleFor(c => c.Reason).MaximumLength(200);
    }
}

public sealed class GrantCreditCommandHandler : IRequestHandler<GrantCreditCommand, string>
{
    private readonly IAccountsDbContext _db;
    private readonly IUsagePeriodProvider _periods;

    public GrantCreditCommandHandler(IAccountsDbContext db, IUsagePeriodProvider periods)
    {
        _db = db;
        _periods = periods;
    }

    /// <returns>The workspace's credit balance afterwards, in USD.</returns>
    public Task<string> Handle(GrantCreditCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
            if (workspace.RequireMember(request.AccountId).Role != WorkspaceRole.Owner)
                throw DomainException.Forbidden("owner-only", "Only an Owner can add credit.");

            var amount = Money.ToMicros(request.AmountUsd);
            return await _db.WithLockedLedgerAsync(workspace.Id, _periods, async (ledger, _, now) =>
            {
                ledger.AddCredit(amount);
                _db.CreditGrants.Add(CreditGrant.Create(
                    workspace.Id, amount, string.IsNullOrWhiteSpace(request.Reason) ? "development grant" : request.Reason!,
                    request.AccountId, now));
                await _db.SaveChangesAsync(cancellationToken);
                return Money.FormatUsd(ledger.CreditMicros);
            }, cancellationToken);
        }, cancellationToken);
}
