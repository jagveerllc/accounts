using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Application.Workspaces;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Billing;

/// <summary>What a plan change does, before it is made: charged now (prorated), or at renewal.</summary>
public sealed record PreviewPlanChangeCommand(string AccountId, string WorkspaceRef, PlanRequest Plan) : IRequest<PlanChangePreviewDto>;

/// <summary>
/// Changes the subscription to <see cref="Plan"/> (saas-design.md 12.5): increases (a product, All Apps, Yearly, seats) are
/// prorated and invoiced at once, and their included usage is granted prorated too; decreases wait for renewal as a
/// pending change. Owners only, except that Admins may add seats (up to 25 at a time and 100 in all). While a change
/// waits for renewal, increases are refused (409 <c>pending-change</c>).
/// </summary>
public sealed record ChangePlanCommand(string AccountId, string WorkspaceRef, PlanRequest Plan) : IRequest<BillingDto>;

/// <summary>Drops the change waiting for renewal. Owners.</summary>
public sealed record DiscardPendingChangeCommand(string AccountId, string WorkspaceRef) : IRequest<BillingDto>;

/// <summary>Cancels at the period end (<c>true</c>) or resumes (<c>false</c>). Owners.</summary>
public sealed record SetCancelAtPeriodEndCommand(string AccountId, string WorkspaceRef, bool Cancel) : IRequest<BillingDto>;

/// <summary>
/// Turns on-demand usage on or off and sets the spend limit per period (saas-design.md 12.5). Owners and Admins, on a paid
/// plan. Turning it on attaches the metered price to the subscription; it stays attached when turned off.
/// </summary>
public sealed record SetOnDemandCommand(string AccountId, string WorkspaceRef, bool Enabled, decimal SpendLimitUsd) : IRequest<BillingDto>;

public sealed class PlanRequestValidator : AbstractValidator<PlanRequest>
{
    public PlanRequestValidator()
    {
        RuleFor(p => p.PreviewRevision).MaximumLength(160);
        RuleFor(p => p.CatalogRevision).MaximumLength(64);
        When(p => p.LookupKeys == null, () =>
        {
            RuleFor(p => p.Products).NotEmpty().WithMessage("Choose at least one product, or All Apps.");
            RuleForEach(p => p.Products).NotEmpty().MaximumLength(40);
            RuleFor(p => p.Products!.Count).LessThanOrEqualTo(20).When(p => p.Products is not null);
            RuleFor(p => p.Interval).NotEmpty().Must(i => BillingCatalog.ParseInterval(i) is not null)
                .WithMessage("The interval is monthly or yearly.");
        }).Otherwise(() =>
        {
            RuleFor(p => p.Products).Empty().WithMessage("Use either product names or offer keys.");
            RuleFor(p => p.LookupKeys).NotEmpty().Must(keys => keys is { Count: <= 20 });
            RuleForEach(p => p.LookupKeys).NotEmpty().MaximumLength(200);
        });
        RuleFor(p => p.Seats).InclusiveBetween(1, 10_000).When(p => p.Seats is not null);
    }
}

public sealed class PreviewPlanChangeCommandValidator : AbstractValidator<PreviewPlanChangeCommand>
{
    public PreviewPlanChangeCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.Plan).NotNull().SetValidator(new PlanRequestValidator());
    }
}

public sealed class ChangePlanCommandValidator : AbstractValidator<ChangePlanCommand>
{
    public ChangePlanCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.Plan).NotNull().SetValidator(new PlanRequestValidator());
    }
}

public sealed class SetOnDemandCommandValidator : AbstractValidator<SetOnDemandCommand>
{
    public SetOnDemandCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.SpendLimitUsd).InclusiveBetween(0, 100_000).PrecisionScale(12, 2, ignoreTrailingZeros: true);
        // A limit of $0 would be on and still refuse everything past the included usage.
        RuleFor(c => c.SpendLimitUsd).GreaterThan(0).When(c => c.Enabled)
            .WithMessage("Set a spend limit above $0 to turn on-demand usage on.");
    }
}

public sealed class PlanChangeCommandHandlers :
    IRequestHandler<PreviewPlanChangeCommand, PlanChangePreviewDto>,
    IRequestHandler<ChangePlanCommand, BillingDto>,
    IRequestHandler<DiscardPendingChangeCommand, BillingDto>,
    IRequestHandler<SetCancelAtPeriodEndCommand, BillingDto>,
    IRequestHandler<SetOnDemandCommand, BillingDto>
{
    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly PriceBook _prices;
    private readonly ProductCatalog _catalog;
    private readonly SubscriptionSync _sync;
    private readonly BillingView _view;
    private readonly LedgerGrants _grants;
    private readonly BillingOptions _options;
    private readonly TimeProvider _time;

    /// <summary>Admins add at most this many seats per change (saas-design.md 12.5's "add a seat"); more is for Owners.</summary>
    public const int AdminSeatStep = 25;

    /// <summary>Admins add seats only up to this total; above it only Owners change seats.</summary>
    public const int AdminSeatCeiling = 100;

    public PlanChangeCommandHandlers(
        IAccountsDbContext db, IBillingGateway gateway, PriceBook prices, ProductCatalog catalog, SubscriptionSync sync,
        BillingView view, LedgerGrants grants, IOptions<BillingOptions> options, TimeProvider time)
    {
        _db = db;
        _gateway = gateway;
        _prices = prices;
        _catalog = catalog;
        _sync = sync;
        _view = view;
        _grants = grants;
        _options = options.Value;
        _time = time;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>The state a change is worked out from: the subscription read fresh from Stripe and recorded.</summary>
    private sealed record Current(StripeSubscription Subscription, PlanShape Shape, string Tier);

    private sealed record Plan(PlanShape Target, PlanChanges.Split Split)
    {
        /// <summary>Nothing is left to do: it is the current plan, or already the scheduled one.</summary>
        public bool InPlace(WorkspaceBilling billing) =>
            Split.Immediate is null && (Split.Pending is { } later
                ? billing.PendingItems is { } scheduled && PlanChanges.Same(scheduled, later)
                : billing.PendingItems is null);
    }

    public async Task<PlanChangePreviewDto> Handle(PreviewPlanChangeCommand request, CancellationToken cancellationToken)
    {
        var (workspace, _) = await LoadAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        return await _db.WithLockedBillingAsync(workspace.Id, async billing =>
        {
            var (_, _, quote, _) = await ReviewAsync(billing, request.AccountId, request.Plan, confirming: false, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
            return quote!; // only confirming leaves it out
        }, cancellationToken);
    }

    // The revision is an optimistic concurrency check, never an authorization credential.
    // Recheck membership, the exact subscription and the provider quote under the same
    // lock as the write. Stripe's proration instant has whole-second precision.
    // The quote is null when confirming a change that is already in place: there is nothing left to do.
    private async Task<(Current Current, Plan Plan, PlanChangePreviewDto? Quote, IReadOnlyList<SubscriptionItemChange> Changes)> ReviewAsync(
        WorkspaceBilling billing, string accountId, PlanRequest request, bool confirming, CancellationToken ct)
    {
        var workspace = await _db.GetForMemberAsync(billing.WorkspaceId, accountId, ct);
        var current = await ReadCurrentAsync(billing, workspace, ct);
        var sub = current.Subscription;
        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        var issued = now;
        var state = Hash(new
        {
            accountId, Workspace = workspace.Id, workspace.MemberCount, workspace.BillableMemberCount, Catalog = _catalog.Revision,
            sub.Id, sub.CustomerId, sub.Status, sub.CancelAtPeriodEnd,
            Items = sub.Items.OrderBy(i => i.Id, StringComparer.Ordinal).Select(i => new
            {
                i.Id, Price = i.Price.Id, i.Quantity, i.CurrentPeriodStart, i.CurrentPeriodEnd
            }),
            billing.PendingItems, billing.PendingEffectiveAt, billing.PendingRequestedAt, billing.PendingRequestedBy
        });
        if (confirming && request.PreviewRevision is { } token)
        {
            var parts = token.Split('.');
            if (parts.Length != 3 ||
                !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out issued) ||
                issued > now || issued < now - 600)
                throw StalePreview();
            if (parts[1] != state)
                return AlreadyInPlace() is { } done ? (current, done, null, []) : throw StalePreview();
        }
        var plan = Decide(request, current, workspace, workspace.RequireMember(accountId).Role, billing);
        if (confirming && request.PreviewRevision is null)
            throw StalePreview();

        var at = DateTimeOffset.FromUnixTimeSeconds(issued).UtcDateTime;
        var items = plan.Split.Immediate ?? plan.Split.Pending;
        if (_catalog.HasInstanceBindings && items != null)
        {
            var admitted = await InstanceMembership.AdmittedAsync(_db, _catalog, accountId, ct, workspace.Id);
            foreach (var line in items)
            {
                if (billing.Items.Any(old => old.Item == line.Item && old.Quantity >= line.Quantity)) continue;
                var price = _catalog.Billing.FindItem(line.Item)!;
                if (!_catalog.ProductsOf(price).All(admitted.Contains) ||
                    price.LimitIncreases.Keys.Any(key => !admitted.Contains(key.Split('.')[0])))
                    throw DomainException.Forbidden("instance-admission", "Join the selected instances before subscribing.");
            }
        }
        var immediate = plan.Split.Immediate is not null;
        var changes = items is null ? [] : Diff(sub, items);
        InvoicePreview? invoice = null;
        if (items is not null)
        {
            var update = new SubscriptionUpdate(changes, immediate ? "always_invoice" : "none",
                ProrationDate: immediate ? at : null);
            invoice = await _gateway.PreviewInvoiceAsync(sub.CustomerId, sub.Id, update, !immediate, ct);
            // A renewal estimate is never a valid substitute for an immediate invoice.
            // Stripe can describe a preview as "upcoming" independently of when the charge is due.
            // Tolerate small clock differences without treating subscription_cycle as an update.
            if (immediate && (invoice is null || invoice.Incomplete ||
                invoice.BillingReason is not (null or "upcoming" or "subscription_update") ||
                invoice.NextPaymentAt > Now.AddSeconds(30)))
                throw new BillingProviderException("The immediate charge could not be estimated. Nothing changed.");
        }
        var revision = string.Create(CultureInfo.InvariantCulture, $"{issued}.{state}.{Hash(new
        {
            issued, state, items, changes, immediate, invoice?.Currency, invoice?.AmountDueCents, invoice?.ProrationCents
        })}");
        if (confirming && request.PreviewRevision != revision)
            throw StalePreview();

        var quote = new PlanChangePreviewDto(
            immediate ? "now" : items is null ? "none" : "renewal",
            BillingFormat.Plan(items ?? billing.Items, _catalog, _prices),
            immediate ? BillingFormat.Cents(invoice!.AmountDueCents) : null,
            !immediate && invoice is not null ? BillingFormat.Cents(invoice.AmountDueCents) : null,
            invoice?.Currency ?? _catalog.Billing.Currency,
            immediate ? at : items is null ? null : billing.CurrentPeriodEnd,
            immediate ? BillingFormat.Cents(invoice!.ProrationCents) : null, revision);
        return (current, plan, quote, changes);

        // The state also differs after the very change this confirms went through and only its answer was lost.
        Plan? AlreadyInPlace()
        {
            try
            {
                var wanted = Decide(request, current, workspace, workspace.RequireMember(accountId).Role, billing);
                return wanted.InPlace(billing) ? wanted : null;
            }
            catch (DomainException)
            {
                return null;
            }
        }

        static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
        static DomainException StalePreview() => DomainException.Conflict("stale-preview",
            "This quote is missing, expired or has changed. Review the latest plan and price before confirming.");
    }

    public async Task<BillingDto> Handle(ChangePlanCommand request, CancellationToken cancellationToken)
    {
        var (workspace, _) = await LoadAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        await _db.WithLockedBillingAsync(workspace.Id, async billing =>
        {
            var (current, plan, quote, changes) = await ReviewAsync(billing, request.AccountId, request.Plan, confirming: true, cancellationToken);
            if (quote is null)
            {
                await _db.SaveChangesAsync(cancellationToken);
                return true;
            }
            var before = Describe(billing.Items);
            if (plan.Split.Immediate is not null)
            {
                // The proration date is in the key: confirming a quote again gets the first answer, a new quote its own.
                var update = new SubscriptionUpdate(changes, "always_invoice", ErrorIfIncomplete: true, ProrationDate: quote.EffectiveAt)
                    .WithKey($"change-{workspace.Id}", current.Subscription);
                var periodStart = billing.CurrentPeriodStart;
                var updated = await _gateway.UpdateSubscriptionAsync(current.Subscription.Id, update, cancellationToken);
                _sync.Apply(billing, updated);
                // An interval change starts a new period, charged at once (error_if_incomplete: it went through only
                // if paid). Its invoice is a proration invoice, which doesn't move the paid-through period by itself.
                if (billing.CurrentPeriodStart != periodStart && billing.CurrentPeriodEnd is { } newEnd &&
                    billing.Status == SubscriptionStatus.Active)
                    billing.MarkPaidThrough(newEnd);
                Log(workspace.Id, WorkspaceActivity.PlanChanged, request.AccountId, before, Describe(billing.Items));
            }
            else if (plan.Split.Pending is { } later)
            {
                billing.SetPending(later, request.AccountId, Now);
                Log(workspace.Id, WorkspaceActivity.PlanChangeScheduled, request.AccountId, before, Describe(later));
            }
            else if (billing.PendingItems is { } dropped)
            {
                billing.ClearPending(); // back to the current plan
                Log(workspace.Id, WorkspaceActivity.PlanChangeDropped, request.AccountId, Describe(dropped), before);
            }
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
        // An increase adds its included usage now, prorated for the rest of the period.
        await _grants.RefreshAsync(workspace.Id, cancellationToken);
        return await _view.ForAsync(workspace, request.AccountId, cancellationToken);
    }

    public async Task<BillingDto> Handle(DiscardPendingChangeCommand request, CancellationToken cancellationToken)
    {
        var (workspace, role) = await LoadAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        const string action = "change the plan";
        if (!BillingRules.CanManage(role))
            throw BillingRules.OwnerOnly(action);
        await _db.WithLockedBillingAsync(workspace.Id, async billing =>
        {
            await _db.RequireManageAsync(workspace.Id, request.AccountId, action, cancellationToken);
            if (billing.PendingItems is { } dropped)
            {
                billing.ClearPending();
                Log(workspace.Id, WorkspaceActivity.PlanChangeDropped, request.AccountId, Describe(dropped), Describe(billing.Items));
            }
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
        return await _view.ForAsync(workspace, request.AccountId, cancellationToken);
    }

    public async Task<BillingDto> Handle(SetCancelAtPeriodEndCommand request, CancellationToken cancellationToken)
    {
        var (workspace, role) = await LoadAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        var action = request.Cancel ? "cancel the subscription" : "resume the subscription";
        if (!BillingRules.CanManage(role))
            throw BillingRules.OwnerOnly(action);
        await _db.WithLockedBillingAsync(workspace.Id, async billing =>
        {
            await _db.RequireManageAsync(workspace.Id, request.AccountId, action, cancellationToken);
            if (!billing.HasLiveSubscription)
                throw BillingRules.NoSubscription();
            // Past the period end of a cancellation the plan has ended, even before Stripe's deletion event: Stripe
            // can't resume it, so nothing is sent.
            if (billing.CancelledAt(Now))
                throw BillingRules.SubscriptionEnded();
            if (!request.Cancel && _catalog.Billing.AnyClosed(billing.RenewingItems))
                throw DomainException.Conflict("sales-closed", "A closed subscription item cannot be renewed.");
            var updated = await _gateway.UpdateSubscriptionAsync(billing.StripeSubscriptionId!,
                new SubscriptionUpdate([], "none", CancelAtPeriodEnd: request.Cancel), cancellationToken);
            var wasCancelling = billing.CancelAtPeriodEnd;
            _sync.Apply(billing, updated);
            if (billing.CancelAtPeriodEnd != wasCancelling)
                Log(workspace.Id, request.Cancel ? WorkspaceActivity.PlanCancelled : WorkspaceActivity.PlanResumed,
                    request.AccountId, Describe(billing.Items), null);
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
        return await _view.ForAsync(workspace, request.AccountId, cancellationToken);
    }

    public async Task<BillingDto> Handle(SetOnDemandCommand request, CancellationToken cancellationToken)
    {
        var (workspace, role) = await LoadAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        const string action = "change on-demand usage";
        if (!BillingRules.CanSpend(role))
            throw BillingRules.OwnerOrAdmin(action);
        var onDemand = _catalog.Billing.OnDemand
            ?? throw DomainException.Conflict("on-demand-unavailable", "On-demand usage isn't offered.");

        await _db.WithLockedBillingAsync(workspace.Id, async billing =>
        {
            await _db.RequireSpendAsync(workspace.Id, request.AccountId, action, cancellationToken);
            if (!PlanCalculator.IsEntitled(billing, Now, _options.PastDueGracePeriod))
                throw BillingRules.PlanRequired("On-demand usage");
            if (request.Enabled && billing.OnDemandItemId is null)
            {
                var interval = billing.Interval ?? BillingInterval.Monthly;
                var key = onDemand.PriceKeys.GetValueOrDefault(interval)
                    ?? throw DomainException.Conflict("on-demand-unavailable", "On-demand usage isn't offered for this interval.");
                var price = _prices.Find(key) ?? throw PlanChanges.PriceUnavailable(key);
                var subscription = await _gateway.GetSubscriptionAsync(billing.StripeSubscriptionId!, cancellationToken)
                    ?? throw BillingRules.NoSubscription();
                if (_sync.OnDemandItem(subscription) is null)
                    subscription = await _gateway.UpdateSubscriptionAsync(subscription.Id,
                        new SubscriptionUpdate([new SubscriptionItemChange(null, price.Id, null)], "none")
                            .WithKey($"on-demand-{workspace.Id}", subscription), cancellationToken);
                _sync.Apply(billing, subscription);
            }
            var before = OnDemandText(billing.OnDemandEnabled, billing.SpendLimitMicros);
            billing.SetOnDemand(request.Enabled, Money.ToMicros(request.SpendLimitUsd));
            var after = OnDemandText(billing.OnDemandEnabled, billing.SpendLimitMicros);
            if (after != before)
                Log(workspace.Id, WorkspaceActivity.OnDemandChanged, request.AccountId, before, after);
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
        return await _view.ForAsync(workspace, request.AccountId, cancellationToken);
    }

    /// <summary>
    /// Adds an activity entry to the billing transaction. Not through the workspace: the billing lock starts from a
    /// cleared change tracker.
    /// </summary>
    private void Log(string workspaceId, string action, string actorAccountId, string? from, string? to) =>
        _db.WorkspaceActivities.Add(WorkspaceActivity.Create(workspaceId, action, Now, actorAccountId, from: from, to: to));

    /// <summary>A plan as the activity log shows it: its label, and its seats when it has more than one.</summary>
    private string? Describe(IReadOnlyList<PlanItem>? items) =>
        BillingFormat.Plan(items, _catalog, _prices) is not { } plan ? null
        : plan.Seats > 1 ? $"{plan.Label} · {plan.Seats} seats" : plan.Label;

    private static string OnDemandText(bool enabled, long spendLimitMicros) =>
        enabled
            ? "on, up to $" + ((decimal)spendLimitMicros / Money.MicrosPerUsd).ToString("#,0.##", CultureInfo.InvariantCulture)
            : "off";

    private async Task<(Workspace Workspace, WorkspaceRole Role)> LoadAsync(string workspaceRef, string accountId, CancellationToken cancellationToken)
    {
        BillingRules.EnsureEnabled(_options);
        var workspace = await _db.GetForMemberAsync(workspaceRef, accountId, cancellationToken);
        await _prices.EnsureLoadedAsync(_gateway, cancellationToken);
        return (workspace, workspace.RequireMember(accountId).Role);
    }

    /// <summary>Reads the subscription from Stripe (so changes start from Stripe's state) and records it.</summary>
    private async Task<Current> ReadCurrentAsync(WorkspaceBilling billing, Workspace workspace, CancellationToken cancellationToken)
    {
        if (!billing.HasLiveSubscription)
            throw BillingRules.NoSubscription();
        var subscription = await _gateway.GetSubscriptionAsync(billing.StripeSubscriptionId!, cancellationToken)
            ?? throw BillingRules.NoSubscription();
        _sync.Apply(billing, subscription);
        if (billing.EndedOn(Now) is not null)
            throw BillingRules.SubscriptionEnded();
        if (billing.PeriodRefunded())
            throw DomainException.Conflict("period-refunded", "The current period was refunded. Wait for renewal before changing the plan.");
        if (billing.Status is not (SubscriptionStatus.Active or SubscriptionStatus.Trialing))
            throw DomainException.Conflict("subscription-not-active",
                "The subscription has an unpaid invoice. Update the payment method under Manage payment methods first.");
        if (billing.CancelAtPeriodEnd)
            throw DomainException.Conflict("subscription-canceling", "The subscription ends at the period end. Resume it first.");
        if (billing.AwaitingPeriodPayment)
        {
            // The invoice.paid webhook may be late or lost: the subscription's latest invoice says for sure.
            if (subscription.LatestInvoiceId is { } latest &&
                (await _gateway.GetInvoiceAsync(latest, cancellationToken))?.PaidThrough(subscription.Id, billing.CurrentPeriodStart) is { } paid)
                billing.MarkPaidThrough(paid);
            if (billing.AwaitingPeriodPayment)
                throw DomainException.Conflict("period-unpaid",
                    "This period's invoice isn't paid yet (Stripe charges it about an hour after renewal). Try again once it's paid.");
        }
        var shape = PlanShape.Of(billing.Items, _catalog)
            ?? throw DomainException.Conflict("unknown-plan", "The subscription's prices aren't in the catalog.");
        return new Current(subscription, shape, PlanShape.TierFor(workspace.Kind));
    }

    /// <summary>Validates the request against the current plan and the caller's role, and splits it into now and renewal.</summary>
    private Plan Decide(PlanRequest request, Current current, Workspace workspace, WorkspaceRole role, WorkspaceBilling? billing)
    {
        if (request.LookupKeys is { } keys && billing is not null)
            return DecideOffers(request, keys, current, workspace, role, billing);
        if (billing is not null && (OfferSelection.ContainsCustom(billing.Items, _catalog) ||
            billing.Items.Any(i => _catalog.Billing.FindItem(i.Item) is { Retired: true })))
            throw DomainException.Conflict("offer-keys-required", "Choose these offers from the current billing page.");
        var products = (request.Products ?? []).Select(p => p.Trim().ToLowerInvariant()).Distinct().ToList();
        var allApps = products.Contains(BillingCatalog.AllApps);
        if (allApps && products.Count > 1)
            throw DomainException.Invalid("invalid-plan", "All Apps already covers a selected product.");
        foreach (var product in products.Where(p => p != BillingCatalog.AllApps && _catalog.FindProduct(p) is null))
            throw DomainException.Invalid("invalid-plan", $"\"{product}\" isn't a product.");

        var interval = BillingCatalog.ParseInterval(request.Interval)!.Value;
        var perSeat = current.Tier == Tiers.Team;
        var seats = perSeat ? request.Seats ?? current.Shape.Seats : 1;
        var target = new PlanShape(allApps, products.Where(p => p != BillingCatalog.AllApps).ToList(), interval, seats);
        var split = PlanChanges.Decompose(current.Shape, target, current.Tier, _catalog);

        var seatsOnly = target.AllApps == current.Shape.AllApps && target.Interval == current.Shape.Interval &&
                        target.Products.Order().SequenceEqual(current.Shape.Products.Order());
        if (!BillingRules.CanManage(role))
        {
            if (!BillingRules.CanSpend(role))
                throw BillingRules.OwnerOrAdmin("change seats");
            if (!seatsOnly || target.Seats <= current.Shape.Seats)
                throw BillingRules.OwnerOnly("change the plan or remove seats");
            if (target.Seats - current.Shape.Seats > AdminSeatStep || target.Seats > AdminSeatCeiling)
                throw DomainException.Forbidden("owner-only",
                    $"Admins can add up to {AdminSeatStep} seats at a time, up to {AdminSeatCeiling} seats in all. Ask an Owner for more.");
        }
        if (split is { Immediate: not null, Pending: not null })
            throw DomainException.Invalid("mixed-change",
                "This change both adds and removes. Make the increase and the decrease as separate changes.");
        if (perSeat && target.Seats < workspace.BillableMemberCount)
            throw DomainException.Conflict("seats-below-members",
                $"{workspace.BillableMemberCount} members take a seat. Remove members or make them Viewers first.");
        if (split.Immediate is not null && billing?.PendingItems is not null)
            throw DomainException.Conflict("pending-change",
                "A change is scheduled for renewal. Cancel the scheduled change before making this one.");
        return new Plan(target, split);
    }

    private Plan DecideOffers(PlanRequest request, IReadOnlyList<string> keys, Current current,
        Workspace workspace, WorkspaceRole role, WorkspaceBilling billing)
    {
        var targetItems = OfferSelection.Select(keys, _catalog, workspace.Kind,
            request.Seats ?? Math.Max(current.Shape.Seats, workspace.BillableMemberCount), request.CatalogRevision, billing.Items);
        var shape = PlanShape.Of(targetItems, _catalog)!;
        if (request.Interval != null && BillingCatalog.ParseInterval(request.Interval) != shape.Interval)
            throw DomainException.Invalid("invalid-plan", "The offer interval does not match the requested interval.");

        // Preserve all hosted proration and mixed-change rules even when a new client uses price keys.
        if (!OfferSelection.ContainsCustom(targetItems, _catalog) && !OfferSelection.ContainsCustom(billing.Items, _catalog) &&
            billing.Items.All(i => _catalog.Billing.FindItem(i.Item) is { Retired: false }))
            return Decide(request with
            {
                Products = shape.AllApps ? [BillingCatalog.AllApps] : shape.Products,
                Interval = BillingCatalog.IntervalKey(shape.Interval), LookupKeys = null, Seats = shape.Seats
            }, current, workspace, role, billing);

        var split = OfferSelection.Transition(billing.Items, targetItems, _catalog);
        if (!BillingRules.CanManage(role))
        {
            if (!BillingRules.CanSpend(role))
                throw BillingRules.OwnerOrAdmin("add seats");
            var sameKeys = billing.Items.Select(i => i.Item).ToHashSet(StringComparer.Ordinal).SetEquals(keys);
            if (!sameKeys || shape.Seats <= current.Shape.Seats ||
                shape.Seats - current.Shape.Seats > AdminSeatStep || shape.Seats > AdminSeatCeiling)
                throw BillingRules.OwnerOnly("change this plan");
        }
        OfferSelection.CheckCapacity(workspace, targetItems, _catalog);
        if (targetItems.Any(i => _catalog.Billing.FindItem(i.Item)!.PerSeat) && shape.Seats < workspace.BillableMemberCount)
            throw DomainException.Conflict("seats-below-members", "Remove paid members before reducing the seat count.");
        if (split.Immediate != null && billing.PendingItems != null)
            throw DomainException.Conflict("pending-change", "Cancel the scheduled change first.");
        return new Plan(shape, split);
    }

    private IReadOnlyList<SubscriptionItemChange> Diff(StripeSubscription subscription, IReadOnlyList<PlanItem> target) =>
        PlanChanges.Diff(_sync.CurrentItems(subscription), target, _catalog, _prices, _sync.OnDemandItem(subscription));
}
