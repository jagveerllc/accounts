using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Usage;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Usage;

public sealed record ReservationResult(string ReservationId, DateTime ExpiresAt);

public sealed record ChargeResult(long ChargedMicros);

/// <summary>
/// Holds the price of an estimated quantity against the workspace's usage pool before a metered action
/// (saas-design.md 12.13). A Team without a paid plan has only its credit; what that can't cover comes out of the acting
/// member's own included usage (<see cref="OwnUsage"/>). Fails with <see cref="UsageLimitException"/> (402) when neither
/// can cover it. A retry with the same idempotency key returns the original reservation.
/// </summary>
/// <param name="ClientId">The calling service client.</param>
/// <param name="Product">The product the client reports for (already checked against the client).</param>
public sealed record CreateReservationCommand(
    string ClientId, string Product, string WorkspaceId, string AccountSub, string Meter, decimal Quantity,
    string IdempotencyKey) : IRequest<ReservationResult>;

/// <summary>Charges the actual quantity of a reservation and releases its hold.</summary>
public sealed record CommitReservationCommand(string Product, string ReservationId, decimal Quantity) : IRequest<ChargeResult>;

/// <summary>Releases a reservation without charge. Releasing again (or after expiry) is a no-op.</summary>
public sealed record ReleaseReservationCommand(string Product, string ReservationId) : IRequest;

/// <summary>
/// Keeps an active reservation alive for a long action: its expiry moves to now + <see cref="Minutes"/> (1 to 15),
/// never earlier, within <c>Usage:ReservationMaxLifetime</c> of its creation.
/// </summary>
public sealed record ExtendReservationCommand(string Product, string ReservationId, int Minutes) : IRequest<ReservationResult>;

internal static class UsageRules
{
    public const decimal MaxQuantity = 1_000_000_000_000m;

    /// <summary>Quantities are stored with 9 decimal places; more would make stored and compared values differ.</summary>
    public const int QuantityScale = 9;

    public static bool IsWorkspaceId(string id) => Ids.IsValid(id, Ids.Workspace);

    /// <summary>
    /// The catalog key of a meter: apps send the product-local name (<c>ai_tokens</c>) with their product, and the key
    /// is <c>{product}.{meter}</c>. An already-qualified name (<c>arxtic.ai_tokens</c>) is accepted when its prefix is
    /// the product; another product's prefix is 400 <c>meter-product-mismatch</c>.
    /// </summary>
    public static string QualifiedMeter(string product, string meter)
    {
        var name = (meter ?? string.Empty).Trim().ToLowerInvariant();
        var dot = name.IndexOf('.');
        if (dot < 0)
            return $"{product}.{name}";
        if (name[..dot] != product)
            throw DomainException.Invalid("meter-product-mismatch",
                $"\"{meter}\" belongs to another product. Send {product}'s meter name, for example \"{name[(dot + 1)..]}\".");
        return name;
    }

    public const string WorkspaceIdMessage = "workspaceId must be ws_ followed by a ULID.";
}

public sealed class CreateReservationCommandValidator : AbstractValidator<CreateReservationCommand>
{
    public CreateReservationCommandValidator()
    {
        RuleFor(c => c.WorkspaceId).Must(UsageRules.IsWorkspaceId).WithMessage(UsageRules.WorkspaceIdMessage);
        RuleFor(c => c.AccountSub).NotEmpty().MaximumLength(255);
        RuleFor(c => c.Meter).NotEmpty().MaximumLength(100);
        RuleFor(c => c.IdempotencyKey).NotEmpty().MaximumLength(200);
        RuleFor(c => c.Quantity).GreaterThan(0).LessThanOrEqualTo(UsageRules.MaxQuantity)
            .PrecisionScale(28, UsageRules.QuantityScale, ignoreTrailingZeros: true);
    }
}

public sealed class CommitReservationCommandValidator : AbstractValidator<CommitReservationCommand>
{
    public CommitReservationCommandValidator()
    {
        RuleFor(c => c.ReservationId).NotEmpty().MaximumLength(64);
        RuleFor(c => c.Quantity).GreaterThanOrEqualTo(0).LessThanOrEqualTo(UsageRules.MaxQuantity)
            .PrecisionScale(28, UsageRules.QuantityScale, ignoreTrailingZeros: true);
    }
}

public sealed class ReleaseReservationCommandValidator : AbstractValidator<ReleaseReservationCommand>
{
    public ReleaseReservationCommandValidator() => RuleFor(c => c.ReservationId).NotEmpty().MaximumLength(64);
}

public sealed class ExtendReservationCommandValidator : AbstractValidator<ExtendReservationCommand>
{
    public const int MaxMinutes = 15;

    public ExtendReservationCommandValidator()
    {
        RuleFor(c => c.ReservationId).NotEmpty().MaximumLength(64);
        RuleFor(c => c.Minutes).InclusiveBetween(1, MaxMinutes);
    }
}

/// <summary>
/// The ledger operations. Each runs under a row lock on the workspace's ledger
/// (<see cref="IAccountsDbContext.WithLockedLedgerAsync"/>), so concurrent requests for one workspace queue up
/// instead of failing, and the idempotency and status checks inside the lock see every earlier result.
/// </summary>
public sealed class UsageCommandHandlers :
    IRequestHandler<CreateReservationCommand, ReservationResult>,
    IRequestHandler<CommitReservationCommand, ChargeResult>,
    IRequestHandler<ReleaseReservationCommand>,
    IRequestHandler<ExtendReservationCommand, ReservationResult>
{
    private readonly IAccountsDbContext _db;
    private readonly ProductCatalog _catalog;
    private readonly EntitlementService _entitlements;
    private readonly IUsagePeriodProvider _periods;
    private readonly UsageOptions _options;

    public UsageCommandHandlers(
        IAccountsDbContext db, ProductCatalog catalog, EntitlementService entitlements, IUsagePeriodProvider periods,
        IOptions<UsageOptions> options)
    {
        _db = db;
        _catalog = catalog;
        _entitlements = entitlements;
        _periods = periods;
        _options = options.Value;
    }

    public Task<ReservationResult> Handle(CreateReservationCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var meterKey = UsageRules.QualifiedMeter(request.Product, request.Meter);
            // A retry of an earlier request gets its reservation, even if the member's access changed since.
            if (await FindReservationByKeyAsync(request, meterKey, cancellationToken) is { } earlier)
                return earlier;

            var meter = RequireMeter(request.Product, meterKey);
            var amount = Price(request.Quantity, meter);
            string? payer = null;
            var reserved = await _db.WithLockedLedgerAsync<ReservationResult?>(request.WorkspaceId.ToLowerInvariant(), _periods, async (ledger, period, now) =>
            {
                if (await FindReservationByKeyAsync(request, meterKey, cancellationToken) is { } concurrent)
                    return concurrent;

                var (workspace, member, entitlements) = await RequireUsableAsync(
                    ledger.WorkspaceId, request.AccountSub, request.Product, cancellationToken);
                // A pool at or below zero (usage committed past its holds) blocks everything until the next
                // period or more credit.
                ledger.ApplyGrant(entitlements.Included, period.Start, period.End, now);
                var available = ledger.Available(entitlements.SpendLimitMicros);
                if (available > 0 && amount <= available)
                    return await HoldAsync(request, ledger, member.AccountId, meter, amount, now, cancellationToken);
                if (!OwnUsage.Applies(workspace.Kind, entitlements))
                    throw new UsageLimitException(workspace.Id, request.Product, amount, available);
                payer = member.AccountId;
                return null;
            }, cancellationToken);
            return reserved ?? await HoldOwnAsync(request, payer!, meter, amount, cancellationToken);
        }, cancellationToken);

    /// <summary>
    /// Holds the price against the member's own included usage, for a Team that has none. Their credit and on-demand usage
    /// are never spent on a team. It is a second transaction: the team's ledger lock is released first, so two ledgers are
    /// never locked at once.
    /// </summary>
    private async Task<ReservationResult> HoldOwnAsync(
        CreateReservationCommand request, string accountId, CatalogMeter meter, long amount, CancellationToken cancellationToken)
    {
        var personal = await OwnUsage.PersonalOf(_db, accountId).SingleAsync(cancellationToken);
        return await _db.WithLockedLedgerAsync(personal.Id, _periods, async (ledger, period, now) =>
        {
            if (await FindReservationByKeyAsync(request, meter.Key, cancellationToken) is { } concurrent)
                return concurrent;
            var entitlements = await _entitlements.ForAsync(personal, cancellationToken);
            ledger.ApplyGrant(entitlements.Included, period.Start, period.End, now);
            var available = ledger.AvailableIncluded;
            if (available <= 0 || amount > available)
                throw UsageLimitException.OwnUsage(request.WorkspaceId.ToLowerInvariant(), request.Product, amount, available);
            return await HoldAsync(request, ledger, accountId, meter, amount, now, cancellationToken);
        }, cancellationToken);
    }

    private async Task<ReservationResult> HoldAsync(
        CreateReservationCommand request, WorkspaceLedger ledger, string accountId, CatalogMeter meter, long amount,
        DateTime now, CancellationToken cancellationToken)
    {
        ledger.Hold(amount);
        var reservation = UsageReservation.Create(
            ledger.WorkspaceId, request.Product, request.ClientId, accountId, meter.Key, request.Quantity, amount,
            request.IdempotencyKey, now, _options.ReservationLifetime);
        _db.Reservations.Add(reservation);
        await _db.SaveChangesAsync(cancellationToken);
        return new ReservationResult(reservation.Id, reservation.ExpiresAt);
    }

    public Task<ChargeResult> Handle(CommitReservationCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var snapshot = await _db.Reservations.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == request.ReservationId.Trim().ToLowerInvariant() && r.Product == request.Product, cancellationToken)
                ?? throw ReservationNotFound();
            if (snapshot.Status == ReservationStatus.Committed && snapshot.CommittedQuantity == request.Quantity)
                return new ChargeResult(snapshot.ChargedMicros ?? 0);

            var meter = RequireMeter(snapshot.Product, snapshot.Meter);
            var amount = Price(request.Quantity, meter);
            return await _db.WithLockedLedgerAsync(snapshot.WorkspaceId, _periods, async (ledger, period, now) =>
            {
                var reservation = await _db.Reservations.FirstAsync(r => r.Id == snapshot.Id, cancellationToken);
                switch (reservation.Status)
                {
                    case ReservationStatus.Committed when reservation.CommittedQuantity == request.Quantity:
                        return new ChargeResult(reservation.ChargedMicros ?? 0);
                    case ReservationStatus.Committed:
                        throw DomainException.Conflict("reservation-committed",
                            "This reservation was already committed with a different quantity.");
                    case ReservationStatus.Released:
                        throw DomainException.Conflict("reservation-released", "This reservation was released.");
                }

                // The usage happened, so the actual quantity is charged even past the hold. An expired
                // reservation's hold is already released.
                if (reservation.Status == ReservationStatus.Active)
                    ledger.ReleaseHold(reservation.HoldMicros);
                var (included, spendLimit) = await IncludedUsageAsync(snapshot.WorkspaceId, cancellationToken);
                ledger.ApplyGrant(included, period.Start, period.End, now);
                var before = UsageAlertRecorder.Snapshot(ledger);
                var charge = ledger.Charge(amount, spendLimit);
                await UsageAlertRecorder.RecordAsync(_db, ledger, before, period, spendLimit, now, cancellationToken);
                await AddOnDemandAsync(reservation.WorkspaceId, period, charge, cancellationToken);
                var record = UsageRecord.Create(reservation.WorkspaceId, reservation.Product, reservation.ClientId,
                    reservation.AccountId, reservation.Meter, request.Quantity, charge, period.Start, now, reservation.Id);
                await _db.AddUsageRecordAsync(record, cancellationToken);
                reservation.MarkCommitted(request.Quantity, amount, record.Id, now);
                await _db.SaveChangesAsync(cancellationToken);
                return new ChargeResult(amount);
            }, cancellationToken);
        }, cancellationToken);

    public Task Handle(ReleaseReservationCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var snapshot = await _db.Reservations.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == request.ReservationId.Trim().ToLowerInvariant() && r.Product == request.Product, cancellationToken)
                ?? throw ReservationNotFound();
            if (snapshot.Status is ReservationStatus.Released or ReservationStatus.Expired)
                return true;

            return await _db.WithLockedLedgerAsync(snapshot.WorkspaceId, _periods, async (ledger, _, now) =>
            {
                var reservation = await _db.Reservations.FirstAsync(r => r.Id == snapshot.Id, cancellationToken);
                switch (reservation.Status)
                {
                    case ReservationStatus.Released or ReservationStatus.Expired:
                        return true;
                    case ReservationStatus.Committed:
                        throw DomainException.Conflict("reservation-committed", "This reservation was already committed.");
                }

                ledger.ReleaseHold(reservation.HoldMicros);
                reservation.MarkReleased(now);
                await _db.SaveChangesAsync(cancellationToken);
                return true;
            }, cancellationToken);
        }, cancellationToken);

    public Task<ReservationResult> Handle(ExtendReservationCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            var snapshot = await _db.Reservations.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == request.ReservationId.Trim().ToLowerInvariant() && r.Product == request.Product, cancellationToken)
                ?? throw ReservationNotFound();
            return await _db.WithLockedLedgerAsync(snapshot.WorkspaceId, _periods, async (_, _, now) =>
            {
                var reservation = await _db.Reservations.FirstAsync(r => r.Id == snapshot.Id, cancellationToken);
                switch (reservation.Status)
                {
                    case ReservationStatus.Committed:
                        throw DomainException.Conflict("reservation-committed", "This reservation was already committed.");
                    case ReservationStatus.Released:
                        throw DomainException.Conflict("reservation-released", "This reservation was released.");
                    case ReservationStatus.Expired:
                        throw ReservationExpired();
                }
                // Past its expiry, even if the sweep hasn't released it yet: extending must not revive it.
                if (reservation.ExpiresAt <= now)
                    throw ReservationExpired();

                var until = now.AddMinutes(request.Minutes);
                var limit = reservation.CreatedAt + _options.ReservationMaxLifetime;
                if (until > limit)
                    throw DomainException.Conflict("reservation-max-lifetime",
                        $"A reservation lives at most {_options.ReservationMaxLifetime.TotalMinutes:0} minutes; this one ends at {limit:u}.");
                reservation.ExtendTo(until);
                await _db.SaveChangesAsync(cancellationToken);
                return new ReservationResult(reservation.Id, reservation.ExpiresAt);
            }, cancellationToken);
        }, cancellationToken);

    /// <param name="meterKey">The qualified key (<see cref="UsageRules.QualifiedMeter"/>).</param>
    private CatalogMeter RequireMeter(string product, string meterKey) =>
        _catalog.FindMeter(product, meterKey)
        ?? throw DomainException.Invalid("unknown-meter",
            $"\"{meterKey[(product.Length + 1)..]}\" isn't a meter of {_catalog.FindProduct(product)?.Name ?? product}.");

    private static long Price(decimal quantity, CatalogMeter meter) =>
        Money.TryPrice(quantity, meter.UnitPriceUsd, out var micros)
            ? micros
            : throw DomainException.Invalid("charge-too-large",
                $"The quantity is too large: a single charge is at most {Money.FormatUsd(Money.MaxChargeMicros)} USD.");

    private async Task<string?> FindAccountIdAsync(
        string sub, CancellationToken cancellationToken, bool replay = false) =>
        await _db.Accounts.AsNoTracking().Where(a => a.Sub == sub && (replay || a.DeletedAt == null)).Select(a => a.Id).FirstOrDefaultAsync(cancellationToken);

    private async Task<ReservationResult?> FindReservationByKeyAsync(
        CreateReservationCommand request, string meterKey, CancellationToken cancellationToken)
    {
        var existing = await _db.Reservations.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Product == request.Product && r.IdempotencyKey == request.IdempotencyKey, cancellationToken);
        if (existing is null)
            return null;
        var accountId = await FindAccountIdAsync(request.AccountSub, cancellationToken, replay: true) ?? "";
        // A team's reservation may be in the member's Personal workspace, which pays for it.
        var workspaceId = request.WorkspaceId.ToLowerInvariant();
        return existing.Matches(workspaceId, accountId, meterKey, request.Quantity) ||
            existing.Matches(await OwnUsage.PersonalOf(_db, accountId).Select(w => w.Id).SingleOrDefaultAsync(cancellationToken) ?? "",
                accountId, meterKey, request.Quantity)
            ? new ReservationResult(existing.Id, existing.ExpiresAt)
            : throw IdempotencyConflict();
    }

    /// <summary>
    /// The workspace (not deleted), the member behind <paramref name="accountSub"/>, and its entitlements; the
    /// member must be allowed to use products (not a Viewer) and the workspace must include the product.
    /// </summary>
    private async Task<(Workspace Workspace, WorkspaceMember Member, WorkspaceEntitlements Entitlements)> RequireUsableAsync(
        string workspaceId, string accountSub, string product, CancellationToken cancellationToken)
    {
        var id = workspaceId.ToLowerInvariant();
        var workspace = await _db.Workspaces.AsNoTracking().Include(w => w.Members)
            .FirstOrDefaultAsync(w => w.Id == id && w.DeletedAt == null, cancellationToken)
            ?? throw Workspace.NotFound();
        // Resolve the instance decision together with the actor. This path holds the wallet row
        // lock, so do not add an account reload or one database round trip per permission check.
        var prefix = InstanceMembership.Scope(product, "");
        var actor = await (from a in _db.Accounts.AsNoTracking()
                           where a.Sub == accountSub && a.DeletedAt == null
                           join d in _db.OperatorDecisions.AsNoTracking()
                               .Where(d => d.Target == id && d.ReplacedAt == null)
                               on prefix + a.Id equals d.Scope into decisions
                           from decision in decisions.DefaultIfEmpty()
                           select new { a.Id, Decision = decision }).SingleOrDefaultAsync(cancellationToken);
        var member = (actor == null ? null : workspace.FindMember(actor.Id))
            ?? throw DomainException.Forbidden("not-a-member", "This account isn't a member of the workspace.");
        if (_catalog.FindProduct(product) is not { } instance ||
            InstanceMembership.EffectiveRole(instance, accountSub, member.Role, member.JoinedAt, actor!.Decision)
                ?.CanUseProducts() != true)
            throw DomainException.Forbidden("role-not-allowed", "Viewers can't use metered features.");

        var entitlements = await _entitlements.ForAsync(workspace, cancellationToken);
        if (!entitlements.Products.ContainsKey(product))
            throw DomainException.Forbidden("product-not-included",
                $"This workspace doesn't include {_catalog.FindProduct(product)?.Name ?? product}.");
        return (workspace, member, entitlements);
    }

    /// <summary>
    /// Adds the billed on-demand part of a charge to the period's total, in the ledger's transaction; the billing
    /// worker reports it to Stripe's meter.
    /// </summary>
    private async Task AddOnDemandAsync(string workspaceId, UsagePeriod period, UsageCharge charge, CancellationToken cancellationToken)
    {
        if (charge.OnDemandBilledMicros <= 0)
            return;
        var row = await _db.OnDemandPeriods.FirstOrDefaultAsync(
            p => p.WorkspaceId == workspaceId && p.PeriodStart == period.Start, cancellationToken);
        if (row is null)
        {
            row = OnDemandPeriod.Create(workspaceId, period.Start, period.End);
            _db.OnDemandPeriods.Add(row);
        }
        row.Add(charge.OnDemandBilledMicros);
    }

    /// <summary>Included usage for the workspace's current period (deleted workspaces included: committed usage still lands).</summary>
    private async Task<(IncludedUsage Included, long? SpendLimit)> IncludedUsageAsync(
        string workspaceId, CancellationToken cancellationToken)
    {
        var workspace = await _db.Workspaces.AsNoTracking().Include(w => w.Members)
            .FirstOrDefaultAsync(w => w.Id == workspaceId, cancellationToken)
            ?? throw Workspace.NotFound();
        var entitlements = await _entitlements.ForAsync(workspace, cancellationToken);
        return (entitlements.Included, entitlements.SpendLimitMicros);
    }

    private static DomainException ReservationExpired() =>
        DomainException.Conflict("reservation-expired",
            "This reservation expired and its hold is released. Commit the usage, or make a new reservation.");

    private static DomainException ReservationNotFound() =>
        DomainException.NotFound("reservation-not-found", "Reservation not found.");

    private static DomainException IdempotencyConflict() =>
        DomainException.Conflict("idempotency-key-reused",
            "This idempotency key was already used for a different request.");
}
