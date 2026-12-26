using System.Globalization;
using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Application.Common;
using Accounts.Application.Workspaces;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Billing;

/// <summary>
/// Starts Stripe Checkout for a workspace's first subscription (saas-design.md 12.6 <c>/checkout</c>): Owners only; Pro on
/// Personal workspaces, Team on teams with seats ≥ billable members. A workspace that already has a subscription
/// changes it instead (409 <c>subscription-exists</c>); one whose subscription ended at its period end subscribes
/// again, also before Stripe's deletion event arrives. The customer is created on first use.
/// </summary>
/// <param name="Product">A product key or <c>all-apps</c>.</param>
public sealed record StartCheckoutCommand(
    string AccountId, string WorkspaceRef, string Product, string Tier, string Interval, int? Seats,
    string? LookupKey = null, string? CatalogRevision = null) : IRequest<RedirectDto>;

public sealed class StartCheckoutCommandValidator : AbstractValidator<StartCheckoutCommand>
{
    public StartCheckoutCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        When(c => c.LookupKey == null, () =>
        {
            RuleFor(c => c.Product).NotEmpty().MaximumLength(40);
            RuleFor(c => c.Tier).NotEmpty().MaximumLength(20);
            RuleFor(c => c.Interval).NotEmpty().MaximumLength(20);
        }).Otherwise(() =>
        {
            RuleFor(c => c.LookupKey).NotEmpty().MaximumLength(200);
            RuleFor(c => c.CatalogRevision).MaximumLength(64);
        });
        RuleFor(c => c.Seats).InclusiveBetween(1, 10_000).When(c => c.Seats is not null);
    }
}

public sealed class StartCheckoutCommandHandler : IRequestHandler<StartCheckoutCommand, RedirectDto>
{
    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly PriceBook _prices;
    private readonly ProductCatalog _catalog;
    private readonly SubscriptionSync _sync;
    private readonly BillingOptions _options;
    private readonly StripeCheckoutOptions _checkout;
    private readonly AppOptions _app;
    private readonly TimeProvider _time;

    public StartCheckoutCommandHandler(
        IAccountsDbContext db, IBillingGateway gateway, PriceBook prices, ProductCatalog catalog, SubscriptionSync sync,
        IOptions<BillingOptions> options, IOptions<StripeCheckoutOptions> checkout, IOptions<AppOptions> app, TimeProvider time)
    {
        _db = db;
        _gateway = gateway;
        _prices = prices;
        _catalog = catalog;
        _sync = sync;
        _options = options.Value;
        _checkout = checkout.Value;
        _app = app.Value;
        _time = time;
    }

    public async Task<RedirectDto> Handle(StartCheckoutCommand request, CancellationToken cancellationToken)
    {
        BillingRules.EnsureEnabled(_options);
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        if (!BillingRules.CanManage(workspace.RequireMember(request.AccountId).Role))
            throw BillingRules.OwnerOnly("choose this workspace's plan");

        var billable = workspace.BillableMemberCount;
        BillingItem item;
        if (request.LookupKey is { } offerKey)
        {
            var selected = OfferSelection.Select([offerKey], _catalog, workspace.Kind, request.Seats ?? billable, request.CatalogRevision);
            OfferSelection.CheckCapacity(workspace, selected, _catalog);
            item = _catalog.Billing.FindItem(offerKey)!;
            if (request.Product.Length > 0 && request.Product != item.Product ||
                request.Tier.Length > 0 && request.Tier != item.Tier ||
                request.Interval.Length > 0 && BillingCatalog.ParseInterval(request.Interval) != item.Interval)
                throw DomainException.Invalid("invalid-plan", "Offer and checkout fields disagree.");
        }
        else
        {
            var tier = request.Tier.Trim().ToLowerInvariant();
            if (tier == Tiers.Enterprise)
                throw DomainException.Invalid("contact-sales", "Enterprise plans are by contract. Contact us instead.");
            if (tier != PlanShape.TierFor(workspace.Kind))
                throw tier == Tiers.Pro
                    ? DomainException.Invalid("wrong-workspace-kind", "Pro is for Personal workspaces. Choose your Personal workspace.")
                    : DomainException.Invalid("wrong-workspace-kind", "Team is for teams. Choose a team, or create one first.");
            var interval = BillingCatalog.ParseInterval(request.Interval)
                ?? throw DomainException.Invalid("invalid-plan", "The interval is monthly or yearly.");
            item = _catalog.Billing.FindItem(request.Product.Trim().ToLowerInvariant(), tier, interval)
                ?? throw DomainException.Invalid("invalid-plan", "That plan isn't offered.");
        }
        if (_catalog.HasInstanceBindings)
        {
            var admitted = await InstanceMembership.AdmittedAsync(_db, _catalog, request.AccountId, cancellationToken, workspace.Id);
            if (!_catalog.ProductsOf(item).All(admitted.Contains))
                throw DomainException.Forbidden("instance-admission", "Join the selected instances before subscribing.");
        }
        var seats = item.PerSeat ? request.Seats ?? billable : 1;
        if (item.PerSeat && seats < billable)
            throw DomainException.Invalid("seats-below-members",
                $"{billable} members take a seat, so the plan needs at least {billable} seats.");

        await _prices.EnsureLoadedAsync(_gateway, cancellationToken);
        var price = _prices.Find(item.Key) ?? throw PlanChanges.PriceUnavailable(item.Key);
        var now = _time.GetUtcNow().UtcDateTime;

        return await _db.WithLockedBillingAsync(workspace.Id, async billing =>
        {
            // Deleting a workspace closes its checkouts under this lock: none may open after that.
            if (await _db.Workspaces.AsNoTracking().AnyAsync(w => w.Id == workspace.Id && w.DeletedAt != null, cancellationToken))
                throw Workspace.NotFound();
            if (billing.HasLiveSubscription && billing.CancelledAt(now))
            {
                // Its plan ended at the period end, but Stripe's deletion event hasn't arrived: Stripe says whether the
                // subscription is closed. Until it is, a new one would be taken for a duplicate (refunded, cancelled).
                await _sync.SyncAsync(billing, billing.StripeSubscriptionId!, cancellationToken);
                if (billing.HasLiveSubscription)
                    throw DomainException.Conflict("subscription-ending",
                        "The subscription ended at its period end, but Stripe hasn't closed it yet. Try again in a few minutes.");
            }
            if (billing.HasLiveSubscription)
                throw DomainException.Conflict("subscription-exists",
                    "This workspace already has a subscription. Change its plan on the Billing page instead.");

            // One open Checkout Session per workspace: the same request gets it again; another one replaces it, so
            // two sessions can't both turn into subscriptions.
            var key = $"{item.Key}x{seats}";
            var previous = billing.CheckoutSessionId;
            if (billing is { CheckoutSessionId: { } open, CheckoutSessionUrl: { } openUrl } && billing.CheckoutExpiresAt > now)
            {
                if (billing.CheckoutKey == key)
                    return new RedirectDto(openUrl);
                if (!await _gateway.ExpireCheckoutSessionAsync(open, cancellationToken))
                    throw DomainException.Conflict("checkout-completed",
                        "A checkout for this workspace has just been paid. Wait a moment and reload the Billing page.");
            }
            billing.ClearCheckout();

            // The idempotency key covers the whole request body: the session it replaces (so A, B, A never reuse a
            // key), what it buys, and its expiry (whole minutes, so a retry within the minute sends the same body).
            var expiresAt = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc)
                .AddMinutes(1).Add(CheckoutLifetime);
            var idempotencyKey = $"checkout-{workspace.Id}-{previous ?? "none"}-{key}-" +
                                 expiresAt.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);

            var customer = await CustomerAsync(billing, workspace, request.AccountId, cancellationToken);
            var success = BillingLinks.BillingPage(_app, workspace.Id, "checkout=success");
            var cancel = BillingLinks.BillingPage(_app, workspace.Id, "checkout=cancelled");
            var started = await _gateway.CreateSubscriptionCheckoutAsync(new SubscriptionCheckout(
                customer, workspace.Id, [new CheckoutLine(price.Id, seats)], success, cancel, _checkout.AutomaticTax,
                idempotencyKey, expiresAt), cancellationToken);
            billing.OpenCheckout(started.Id, started.Url, key, started.ExpiresAt);
            await _db.SaveChangesAsync(cancellationToken);
            return new RedirectDto(started.Url);
        }, cancellationToken);
    }

    /// <summary>How long a subscription Checkout Session stays open at least (Stripe's minimum is 30 minutes).</summary>
    public static readonly TimeSpan CheckoutLifetime = TimeSpan.FromMinutes(31);

    private async Task<string> CustomerAsync(
        WorkspaceBilling billing, Workspace workspace, string accountId, CancellationToken cancellationToken) =>
        await CheckoutCustomers.EnsureAsync(_db, _gateway, billing, workspace, accountId, cancellationToken);
}

/// <summary>Stripe Checkout settings the application needs (from <c>Stripe:AutomaticTax</c>).</summary>
public sealed class StripeCheckoutOptions
{
    /// <summary>Stripe Tax on Checkout, subscriptions and previews.</summary>
    public bool AutomaticTax { get; set; }
}

internal static class CheckoutCustomers
{
    /// <summary>The workspace's Stripe customer, created on first use (one per workspace, metadata <c>workspace_id</c>).</summary>
    public static async Task<string> EnsureAsync(
        IAccountsDbContext db, IBillingGateway gateway, WorkspaceBilling billing, Workspace workspace, string accountId,
        CancellationToken cancellationToken)
    {
        if (billing.StripeCustomerId is { } existing)
            return existing;
        var account = await db.Accounts.AsNoTracking().FirstAsync(a => a.Id == accountId, cancellationToken);
        var name = workspace.Kind == WorkspaceKind.Personal ? account.Name : workspace.Name;
        var customer = await gateway.CreateCustomerAsync(workspace.Id, name, account.Email.Length > 0 ? account.Email : null, cancellationToken);
        billing.SetCustomer(customer);
        await db.SaveChangesAsync(cancellationToken);
        return customer;
    }
}

/// <summary>
/// Buys a credit pack with a one-time Checkout payment. Owners and Admins, on any tier (saas-design.md 12.3). The credit is
/// added when Stripe reports the payment (<c>checkout.session.completed</c>).
/// </summary>
public sealed record BuyCreditCommand(string AccountId, string WorkspaceRef, string Pack) : IRequest<RedirectDto>;

public sealed class BuyCreditCommandValidator : AbstractValidator<BuyCreditCommand>
{
    public BuyCreditCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
        RuleFor(c => c.Pack).NotEmpty().MaximumLength(200);
    }
}

public sealed class BuyCreditCommandHandler : IRequestHandler<BuyCreditCommand, RedirectDto>
{
    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly PriceBook _prices;
    private readonly ProductCatalog _catalog;
    private readonly BillingOptions _options;
    private readonly StripeCheckoutOptions _checkout;
    private readonly AppOptions _app;

    public BuyCreditCommandHandler(
        IAccountsDbContext db, IBillingGateway gateway, PriceBook prices, ProductCatalog catalog, IOptions<BillingOptions> options,
        IOptions<StripeCheckoutOptions> checkout, IOptions<AppOptions> app)
    {
        _db = db;
        _gateway = gateway;
        _prices = prices;
        _catalog = catalog;
        _options = options.Value;
        _checkout = checkout.Value;
        _app = app.Value;
    }

    public async Task<RedirectDto> Handle(BuyCreditCommand request, CancellationToken cancellationToken)
    {
        BillingRules.EnsureEnabled(_options);
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        if (!BillingRules.CanSpend(workspace.RequireMember(request.AccountId).Role))
            throw BillingRules.OwnerOrAdmin("buy credit");
        var pack = _catalog.Billing.CreditPacks.GetValueOrDefault(request.Pack.Trim().ToLowerInvariant())
            ?? throw DomainException.Invalid("invalid-credit-pack", "That credit pack isn't offered.");

        await _prices.EnsureLoadedAsync(_gateway, cancellationToken);
        var price = _prices.Find(pack.Key) ?? throw PlanChanges.PriceUnavailable(pack.Key);
        var metadata = new Dictionary<string, string>
        {
            ["workspace_id"] = workspace.Id,
            ["credit_pack"] = pack.Key,
            ["credit_micros"] = pack.CreditMicros.ToString(CultureInfo.InvariantCulture),
            ["account_id"] = request.AccountId
        };
        return await _db.WithLockedBillingAsync(workspace.Id, async locked =>
        {
            // Deletion closes open sessions under the same lock. Membership can change while we wait for Stripe's
            // price or for that lock.
            var team = await _db.GetForMemberAsync(workspace.Id, request.AccountId, cancellationToken);
            if (!BillingRules.CanSpend(team.RequireMember(request.AccountId).Role))
                throw BillingRules.OwnerOrAdmin("buy credit");

            var customer = await CheckoutCustomers.EnsureAsync(_db, _gateway, locked, team, request.AccountId, cancellationToken);
            var url = await _gateway.CreatePaymentCheckoutAsync(new PaymentCheckout(
                customer, team.Id, price.Id, metadata,
                BillingLinks.BillingPage(_app, team.Id, "credit=success"),
                BillingLinks.BillingPage(_app, team.Id, "credit=cancelled"),
                _checkout.AutomaticTax),
                cancellationToken);
            return new RedirectDto(url);
        }, cancellationToken);
    }
}

/// <summary>
/// Opens Stripe's customer portal for invoices, payment methods and billing details (plan changes happen in the
/// account center). Owners only.
/// </summary>
public sealed record CreatePortalSessionCommand(string AccountId, string WorkspaceRef) : IRequest<RedirectDto>;

public sealed class CreatePortalSessionCommandValidator : AbstractValidator<CreatePortalSessionCommand>
{
    public CreatePortalSessionCommandValidator()
    {
        RuleFor(c => c.WorkspaceRef).NotEmpty().MaximumLength(64);
    }
}

public sealed class CreatePortalSessionCommandHandler : IRequestHandler<CreatePortalSessionCommand, RedirectDto>
{
    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly BillingOptions _options;
    private readonly AppOptions _app;

    public CreatePortalSessionCommandHandler(
        IAccountsDbContext db, IBillingGateway gateway, IOptions<BillingOptions> options, IOptions<AppOptions> app)
    {
        _db = db;
        _gateway = gateway;
        _options = options.Value;
        _app = app.Value;
    }

    public async Task<RedirectDto> Handle(CreatePortalSessionCommand request, CancellationToken cancellationToken)
    {
        BillingRules.EnsureEnabled(_options);
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        if (!BillingRules.CanManage(workspace.RequireMember(request.AccountId).Role))
            throw BillingRules.OwnerOnly("manage payment methods and invoices");
        var customer = await _db.WorkspaceBillings.AsNoTracking()
            .Where(b => b.WorkspaceId == workspace.Id)
            .Select(b => b.StripeCustomerId)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw DomainException.Conflict("no-customer", "This workspace has no invoices or payment methods yet.");

        var url = await _gateway.CreatePortalSessionAsync(
            customer, BillingLinks.BillingPage(_app, workspace.Id), cancellationToken);
        return new RedirectDto(url);
    }
}
