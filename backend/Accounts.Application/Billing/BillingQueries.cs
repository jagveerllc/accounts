using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Application.Usage;
using Accounts.Application.Workspaces;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Billing;

/// <summary>The plans, credit packs and their Stripe prices (the in-app pricing page and checkout).</summary>
public sealed record GetPricingQuery(string AccountId) : IRequest<PricingDto>;

public sealed class GetPricingQueryHandler : IRequestHandler<GetPricingQuery, PricingDto>
{
    private readonly ProductCatalog _catalog;
    private readonly PriceBook _prices;
    private readonly IBillingGateway _gateway;
    private readonly BillingOptions _options;

    private readonly IAccountsDbContext _db;

    public GetPricingQueryHandler(ProductCatalog catalog, PriceBook prices, IBillingGateway gateway,
        IOptions<BillingOptions> options, IAccountsDbContext db)
    {
        _db = db;
        _catalog = catalog;
        _prices = prices;
        _gateway = gateway;
        _options = options.Value;
    }

    public async Task<PricingDto> Handle(GetPricingQuery request, CancellationToken cancellationToken)
    {
        if (_options.Enabled)
            await _prices.EnsureLoadedAsync(_gateway, cancellationToken);
        var pricing = BillingFormat.Pricing(_options.Enabled, _catalog, _prices);
        if (!_catalog.HasInstanceBindings) return pricing;
        var allowed = await InstanceMembership.AdmittedAsync(_db, _catalog, request.AccountId, cancellationToken);
        var visible = pricing.Plans.Where(plan => plan.Profiles.Keys.All(allowed.Contains) &&
            plan.LimitIncreases.Keys.All(key => allowed.Contains(key.Split('.')[0]))).ToArray();
        var keys = visible.Select(p => p.LookupKey).ToHashSet(StringComparer.Ordinal);
        return pricing with
        {
            Products = pricing.Products.Where(p => allowed.Contains(p.Key)).ToArray(),
            Plans = visible.Where(p => p.CompatibleWith.All(keys.Contains)).ToArray()
        };
    }
}

/// <summary>A workspace's plan, seats, status, pending change, credit and on-demand settings. Every member may read it.</summary>
public sealed record GetBillingQuery(string AccountId, string WorkspaceRef) : IRequest<BillingDto>;

public sealed class GetBillingQueryValidator : AbstractValidator<GetBillingQuery>
{
    public GetBillingQueryValidator() => RuleFor(q => q.WorkspaceRef).NotEmpty().MaximumLength(64);
}

public sealed class GetBillingQueryHandler : IRequestHandler<GetBillingQuery, BillingDto>
{
    private readonly IAccountsDbContext _db;
    private readonly BillingView _view;

    public GetBillingQueryHandler(IAccountsDbContext db, BillingView view)
    {
        _db = db;
        _view = view;
    }

    public async Task<BillingDto> Handle(GetBillingQuery request, CancellationToken cancellationToken)
    {
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        return await _view.ForAsync(workspace, request.AccountId, cancellationToken);
    }
}

/// <summary>Builds <see cref="BillingDto"/> for a loaded workspace.</summary>
public sealed class BillingView
{
    private readonly IAccountsDbContext _db;
    private readonly ProductCatalog _catalog;
    private readonly PriceBook _prices;
    private readonly IBillingGateway _gateway;
    private readonly IUsagePeriodProvider _periods;
    private readonly BillingOptions _options;
    private readonly TimeProvider _time;

    public BillingView(
        IAccountsDbContext db, ProductCatalog catalog, PriceBook prices, IBillingGateway gateway, IUsagePeriodProvider periods,
        IOptions<BillingOptions> options, TimeProvider time)
    {
        _db = db;
        _catalog = catalog;
        _prices = prices;
        _gateway = gateway;
        _periods = periods;
        _options = options.Value;
        _time = time;
    }

    public async Task<BillingDto> ForAsync(Workspace workspace, string accountId, CancellationToken cancellationToken)
    {
        var role = workspace.RequireMember(accountId).Role;
        var now = _time.GetUtcNow().UtcDateTime;
        if (_options.Enabled)
            await _prices.EnsureLoadedAsync(_gateway, cancellationToken);

        var billing = await _db.WorkspaceBillings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.WorkspaceId == workspace.Id, cancellationToken);
        var ledger = await _db.Ledgers.AsNoTracking().FirstOrDefaultAsync(l => l.WorkspaceId == workspace.Id, cancellationToken);
        var period = await _periods.GetPeriodAsync(workspace.Id, now, cancellationToken);
        var billed = ledger is not null && ledger.PeriodStart >= period.Start ? ledger.OnDemandBilledMicros : 0;

        var grace = _options.PastDueGracePeriod;
        var entitled = _options.Enabled && billing is not null && PlanCalculator.IsEntitled(billing, now, grace);
        SubscriptionDto? subscription = null;
        if (billing?.StripeSubscriptionId is not null)
        {
            var retained = billing.RetainedUntil > now ? billing.RetainedItems : null;
            var endedAt = billing.EndedOn(now);
            var allowed = _catalog.HasInstanceBindings && !BillingRules.CanSpend(role)
                ? await InstanceMembership.AdmittedAsync(_db, _catalog, accountId, cancellationToken, workspace.Id)
                : null;

            PlanDto? VisiblePlan(IReadOnlyList<PlanItem>? lines)
            {
                var plan = BillingFormat.Plan(lines, _catalog, _prices);
                if (plan == null || allowed == null || plan.Products.All(allowed.Contains)) return plan;
                // Billing owners and admins still need accurate invoices. Other members see the
                // shared seat and wallet totals without names or lookup keys of private offers.
                return plan with
                {
                    Label = "Workspace subscription", Tier = PlanShape.TierFor(workspace.Kind), AllApps = false,
                    Products = plan.Products.Where(allowed.Contains).ToArray(), Items = []
                };
            }
            subscription = new SubscriptionDto(
                ToSnake(billing.Status),
                entitled,
                VisiblePlan(billing.Items),
                billing.CurrentPeriodStart,
                billing.CurrentPeriodEnd,
                billing.CancelAtPeriodEnd,
                billing.Status == SubscriptionStatus.PastDue,
                billing.GraceEndsAt(grace),
                VisiblePlan(billing.PendingItems),
                billing.PendingItems is null ? null : billing.PendingEffectiveAt ?? billing.CurrentPeriodEnd,
                VisiblePlan(retained),
                retained is null ? null : billing.RetainedUntil,
                endedAt is not null,
                endedAt);
        }

        var since = now - TimeSpan.FromDays(30);
        var duplicate = await _db.DuplicateSubscriptions.AsNoTracking()
            .Where(d => d.WorkspaceId == workspace.Id && (d.CanceledAt == null || d.CanceledAt > since))
            .OrderByDescending(d => d.DetectedAt)
            .FirstOrDefaultAsync(cancellationToken);
        var spend = BillingRules.CanSpend(role) && _options.Enabled;
        var plan = _options.Enabled ? PlanCalculator.Compute(billing, _catalog, now, grace) : null;
        var included = EntitlementCalculator.Compute(_catalog, workspace.Kind, workspace.BillableMemberCount, plan).IncludedUsageMicros;
        return new BillingDto(
            workspace.Id,
            workspace.Kind == WorkspaceKind.Personal ? "personal" : "team",
            _options.Enabled,
            PlanShape.TierFor(workspace.Kind),
            new BillingPermissionsDto(
                CanManage: _options.Enabled && BillingRules.CanManage(role),
                CanAddSeats: spend && workspace.Kind == WorkspaceKind.Team,
                CanBuyCredit: spend,
                CanSetSpendLimit: spend && entitled,
                CanViewInvoices: spend),
            subscription,
            new OnDemandDto(
                entitled && _catalog.Billing.OnDemand is not null,
                billing?.OnDemandEnabled ?? false,
                Money.FormatUsd(billing?.SpendLimitMicros ?? 0),
                Money.FormatUsd(billed)),
            Money.FormatUsd(ledger?.CreditMicros ?? 0),
            Money.FormatUsd(included),
            workspace.BillableMemberCount,
            billing?.StripeCustomerId is not null,
            _catalog.Billing.ContactUrl,
            duplicate is null
                ? null
                : new DuplicateSubscriptionDto(duplicate.SubscriptionId, duplicate.DetectedAt,
                    duplicate.IsResolved ? "cancelled" : "pending", duplicate.Refunded, duplicate.CanceledAt));
    }

    public static string ToSnake(SubscriptionStatus status) => status switch
    {
        SubscriptionStatus.PastDue => "past_due",
        SubscriptionStatus.IncompleteExpired => "incomplete_expired",
        _ => status.ToString().ToLowerInvariant()
    };
}

/// <summary>An invoice in the billing page's history. Amounts are decimal strings in major units (<c>"30.00"</c>).</summary>
public sealed record InvoiceDto(
    string Id, string? Number, string Status, string Total, string AmountDue, string AmountPaid, string Currency,
    DateTime Created, string? HostedUrl, string? PdfUrl);

/// <summary>Who the workspace's invoices and receipts are for: the Stripe customer's billing name and email.</summary>
public sealed record BillingCustomerDto(string? Name, string? Email);

/// <param name="Customer">Null before the first checkout.</param>
public sealed record InvoicesDto(IReadOnlyList<InvoiceDto> Invoices, BillingCustomerDto? Customer = null);

/// <summary>
/// The workspace's latest invoices from Stripe, newest first, and who they are for (the customer's billing name and
/// email), for Owners and Admins.
/// </summary>
public sealed record GetInvoicesQuery(string AccountId, string WorkspaceRef) : IRequest<InvoicesDto>
{
    public const int Limit = 24;
}

public sealed class GetInvoicesQueryValidator : AbstractValidator<GetInvoicesQuery>
{
    public GetInvoicesQueryValidator() => RuleFor(q => q.WorkspaceRef).NotEmpty().MaximumLength(64);
}

public sealed class GetInvoicesQueryHandler : IRequestHandler<GetInvoicesQuery, InvoicesDto>
{
    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly BillingOptions _options;

    public GetInvoicesQueryHandler(IAccountsDbContext db, IBillingGateway gateway, IOptions<BillingOptions> options)
    {
        _db = db;
        _gateway = gateway;
        _options = options.Value;
    }

    public async Task<InvoicesDto> Handle(GetInvoicesQuery request, CancellationToken cancellationToken)
    {
        BillingRules.EnsureEnabled(_options);
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        if (!BillingRules.CanSpend(workspace.RequireMember(request.AccountId).Role))
            throw BillingRules.OwnerOrAdmin("see invoices");

        var customer = await _db.WorkspaceBillings.AsNoTracking().Where(b => b.WorkspaceId == workspace.Id)
            .Select(b => b.StripeCustomerId).FirstOrDefaultAsync(cancellationToken);
        if (customer is null)
            return new InvoicesDto([]);
        var listing = _gateway.ListInvoicesAsync(customer, GetInvoicesQuery.Limit, cancellationToken);
        var details = _gateway.GetCustomerAsync(customer, cancellationToken);
        await Task.WhenAll(listing, details);
        var invoices = await listing;
        var billed = await details is { Deleted: false } c ? new BillingCustomerDto(c.Name, c.Email) : null;
        return new InvoicesDto(invoices
            .Select(i => new InvoiceDto(i.Id, i.Number, i.Status, BillingFormat.Cents(i.TotalCents),
                BillingFormat.Cents(i.AmountDueCents), BillingFormat.Cents(i.AmountPaidCents), i.Currency,
                DateTime.SpecifyKind(i.Created, DateTimeKind.Utc), SafeUrl(i.HostedUrl), SafeUrl(i.PdfUrl)))
            .ToList(), billed);
    }

    /// <summary>Only https links reach the page.</summary>
    private static string? SafeUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? url : null;
}

public sealed record GetUpcomingInvoiceQuery(string AccountId, string WorkspaceRef) : IRequest<UpcomingInvoiceDto>;

public sealed class GetUpcomingInvoiceQueryValidator : AbstractValidator<GetUpcomingInvoiceQuery>
{
    public GetUpcomingInvoiceQueryValidator() => RuleFor(q => q.WorkspaceRef).NotEmpty().MaximumLength(64);
}

public sealed class GetUpcomingInvoiceQueryHandler : IRequestHandler<GetUpcomingInvoiceQuery, UpcomingInvoiceDto>
{
    private readonly IAccountsDbContext _db;
    private readonly IBillingGateway _gateway;
    private readonly ProductCatalog _catalog;
    private readonly BillingOptions _options;

    public GetUpcomingInvoiceQueryHandler(
        IAccountsDbContext db, IBillingGateway gateway, ProductCatalog catalog, IOptions<BillingOptions> options)
    {
        _db = db;
        _gateway = gateway;
        _catalog = catalog;
        _options = options.Value;
    }

    public async Task<UpcomingInvoiceDto> Handle(GetUpcomingInvoiceQuery request, CancellationToken cancellationToken)
    {
        BillingRules.EnsureEnabled(_options);
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        if (!BillingRules.CanSpend(workspace.RequireMember(request.AccountId).Role))
            throw BillingRules.OwnerOrAdmin("see invoices");

        var billing = await _db.WorkspaceBillings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.WorkspaceId == workspace.Id, cancellationToken);
        var none = new UpcomingInvoiceDto(false, null, _catalog.Billing.Currency, null, []);
        if (billing is not { HasLiveSubscription: true, StripeCustomerId: { } customer, StripeSubscriptionId: { } subscription } ||
            billing.CancelAtPeriodEnd)
            return none;

        var preview = await _gateway.PreviewInvoiceAsync(customer, subscription, null, false, cancellationToken);
        return preview is null
            ? none
            : new UpcomingInvoiceDto(true, BillingFormat.Cents(preview.AmountDueCents), preview.Currency, preview.NextPaymentAt,
                preview.Lines.Select(l => new InvoiceLineDto(l.Description, BillingFormat.Cents(l.AmountCents), l.Proration)).ToList());
    }
}
