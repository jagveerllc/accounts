using System.Globalization;
using System.Text.Json;
using Accounts.Infrastructure.Persistence;
using Accounts.Domain.Common;
using Microsoft.EntityFrameworkCore;
using Accounts.Application.Administration;
using Accounts.Application.Catalog;
using Accounts.Application.Commerce;
using Accounts.Domain.Entitlements;
using Accounts.Application.Billing;
using Accounts.Infrastructure.Stripe;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Commerce;

/// <summary>Only the existing marketplace operations under the pinned deployment policy. No arbitrary provider request or amount.</summary>
public sealed class MarketplaceResource(AccountsDbContext db, IOptions<AdministrationOptions> options, TimeProvider time,
    IOptions<MarketplaceOptions> policy, MarketStore store, MarketplaceStripe stripe)
    : ReviewedResource(db, options, time, Describe(options.Value.LiveMarketplace))
{
    public static AdminResource Definition { get; } = Define("marketplace", AdminGroups.Creators, "Payments and refunds",
        "Test mode: no real money moves. Payments that need a decision, and anything that Stripe hasn't confirmed. Search by order or reference.",
        [new("name", "Title"), new("kind", "Type"), new("amount", "Paid"), new("state", "Status"), new("target", "Reference"), new("details", "Details")],
        [new("records", "To decide", Queue: true)],
        new("release", "Release payment", "The seller gets their share as usual. For a payment that was held."),
        new("refund", "Refund", "The buyer gets back everything that is left of the payment."),
        new("reconcile", "Reconcile buyer remedy",
            "Count overlapping refunds and chargebacks once. Enter the verified total and the case ID. No refund is sent.",
            Fields: [new("remedy", "Distinct cents and evidence ID (e.g. 2000 case_42)", "text", true, 96)]),
        new("resolve", "Resolve refund request", "Close a buyer request after review. No money is moved."),
        new("loss", "Review permanent loss",
            "Confirm retirement or permanent legal removal across releases. Hold this payment for a separate decision. No refund is sent.",
            Fields: [new("evidence", "New evidence ID (retired-ID or legal-ID)", "text", true, 80)]),
        new("retry", "Retry event", "Requeue a failed marketplace event."),
        new("recover", "Recover checkout", "Verify a missing checkout against the existing order.",
            Fields: [new("providerId", "Verified Checkout Session ID", "text", true, 255)]),
        new("check", "Check transfer", "Look up an uncertain movement at the provider."),
        new("confirm", "Confirm transfer", "Verify evidence for the original transfer or reversal.",
            Fields: [new("providerId", "Verified movement ID", "text", true, 255)]));

    private readonly LiveMarketplaceApproval? _approval = options.Value.LiveMarketplace;
    protected override bool External => true;
    protected override string ViewOf(AdminItem target) => target.Values["state"] == "History" ? Past : base.ViewOf(target);
    protected override bool CanPropose(AdministrationGrant grant) =>
        SoleOperator || !policy.Value.Live || !grant.Assigned("marketplace.approve");

    public static AdminResource Describe(LiveMarketplaceApproval? live)
    {
        if (live == null) return Definition;
        if (!live.Valid()) throw new InvalidDataException("Invalid live marketplace approval.");
        return Definition with
        {
            Label = "Payments and refunds (live)",
            Description = $"LIVE · {live.InstallationId} · {live.PlatformAccount} · {live.ApprovalId}. These decisions move real money. Check the amounts and references.",
            Actions = Definition.Actions.Where(a => a.Id is "approve" or "reject" || live.Actions.Contains(a.Id)).ToArray()
        };
    }

    private void RequireBound()
    {
        var market = policy.Value;
        var live = _approval;
        if (!market.Enabled || market.Live != (live != null) || live != null && !live.Matches(market)) throw Denied();
    }

    private static string Id(JsonElement item) => item.GetProperty("kind").GetString() == "title"
        ? "loss-" + item.GetProperty("reference").GetString()
        : CatalogProposal.Digest(new { kind = item.GetProperty("kind").GetString(), reference = item.GetProperty("reference").GetString() });

    private AdminItem QueueRow(JsonElement item, int aborted)
    {
        var kind = item.GetProperty("kind").GetString()!;
        var payment = kind == "title" ? item : item.GetProperty("payment");
        string[] operations = !item.GetProperty("ready").GetBoolean() ? [] : kind switch
        {
            "payment" when payment.GetProperty("creatorDispute").GetBoolean() =>
                DisputeActions(payment),
            "payment" when payment.GetProperty("refundRequested").GetBoolean() => ["refund"],
            "payment" when payment.GetProperty("reason").GetString() != "pending" =>
                payment.GetProperty("gross").GetInt64() > payment.GetProperty("refunded").GetInt64()
                    ? ["refund", "release"] : ["release"],
            "movement" => ["check", "confirm"],
            "checkout" => ["recover"],
            "event" => ["retry"],
            "refund-request" => ["resolve"],
            "title" => ["loss"],
            _ => []
        };
        var scope = policy.Value;
        var revision = CatalogProposal.Digest(new { item, scope.PlatformAccount, scope.InstallationId, scope.Live, aborted });
        if (_approval is { } live)
        {
            // Live decisions must have a traceable order so neither side can review its own money. A sole operator may.
            operations = SoleOperator || item.GetProperty("order_id").ValueKind == JsonValueKind.String
                ? operations.Where(live.Actions.Contains).ToArray() : [];
            revision = CatalogProposal.Digest(new { revision, live.ApprovalId, actions = live.Actions.Order(StringComparer.Ordinal) });
        }
        var state = kind == "title" ? TitleStatus(item) : operations.Length == 0 ? "Waiting" : "Pending";
        return Row(Id(item), revision, kind, item.GetProperty("reference").GetString()!,
            state, Detail(item), operations, Named(item))
            with { ScopeId = item.GetProperty("order_id").GetString() ?? "event-" + Id(item) };
    }

    private static string TitleStatus(JsonElement item)
    {
        if (item.GetProperty("gross").ValueKind == JsonValueKind.Null) return "No capture · recheck";
        if (item.GetProperty("pending").GetBoolean()) return "Pending · recheck";
        if (item.GetProperty("verify_overlap").GetBoolean()) return "Verify refund and dispute overlap";
        var left = item.GetProperty("remaining_upper_bound").GetInt64();
        if (left == 0) return "Settled";
        return Usd(left) + " left · " + (item.GetProperty("disputed").GetInt64() > 0 ? "check dispute" :
            item.GetProperty("review").GetBoolean() ? "payment under review" :
            item.GetProperty("ready").GetBoolean() ? "verify permanent loss" : "check listing and payment");
    }

    private static string[] DisputeActions(JsonElement payment)
    {
        var requested = payment.GetProperty("refundRequested").GetBoolean();
        var gross = payment.GetProperty("gross").GetInt64();
        var refunded = payment.GetProperty("refunded").GetInt64();
        if (Math.Max(refunded, payment.GetProperty("disputed").GetInt64()) == gross ||
            payment.GetProperty("confirmedRemedy") is { ValueKind: JsonValueKind.Number } remedy && remedy.GetInt64() == gross)
            return requested ? [] : ["release"];
        if (requested || refunded > 0 && payment.GetProperty("confirmedRemedy").ValueKind == JsonValueKind.Null)
            return ["reconcile"];
        return refunded == 0 ? ["release"] : ["reconcile", "release"];
    }

    // The evidence reference is opaque. No customer details or documents enter the operator queue.
    private static (long Total, string Evidence) Remedy(string? value, JsonElement payment)
    {
        if (payment.ValueKind != JsonValueKind.Object || value?.Split(' ') is not [var cents, var evidence] ||
            !long.TryParse(cents, NumberStyles.None, CultureInfo.InvariantCulture, out var total) ||
            evidence.Length is < 3 or > 80 || !evidence.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw Invalid();
        var refunded = payment.GetProperty("refunded").GetInt64();
        var disputed = payment.GetProperty("disputed").GetInt64();
        if (total < Math.Max(refunded, disputed) || total > payment.GetProperty("gross").GetInt64() ||
            total - disputed > refunded)
            throw Invalid();
        return (total, evidence);
    }

    private static string Detail(JsonElement item)
    {
        var text = string.Join(" · ", Facts(item));
        return text.Length > 2000 ? text[..1999] + "…" : text;
    }

    /// <summary>The title that was paid for and the amount, where the record has them.</summary>
    private static (string, string)[] Named(JsonElement item)
    {
        var payment = item.TryGetProperty("payment", out var held) && held.ValueKind == JsonValueKind.Object ? held : item;
        return
        [
            ("name", Text("label") ?? Words(Text("kind") ?? Text("action") ?? "record")),
            ("amount", payment.TryGetProperty("gross", out var gross) && gross.ValueKind == JsonValueKind.Number &&
                payment.TryGetProperty("currency", out var currency) && currency.GetString() == "usd" ? Usd(gross.GetInt64()) : "")
        ];
        string? Text(string key) => new[] { payment, item }.Select(part => part.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null).FirstOrDefault(value => value != null);
    }

    /// <summary>What a record says, in words: "The harbor · reason full refund requested · gross 442 cents".</summary>
    private static IEnumerable<string> Facts(JsonElement item)
    {
        var unit = item.TryGetProperty("currency", out var currency) && currency.ValueKind == JsonValueKind.String
            ? currency.GetString() == "usd" ? " cents" : " " + currency.GetString()!.ToUpperInvariant() + " minor units" : "";
        // Its title first, without the wording of its license: the version is there too.
        foreach (var fact in item.EnumerateObject().Where(p => p.Name != "license").OrderBy(p => p.Name == "label" ? 0 : p.Value.ValueKind == JsonValueKind.Object ? 1 : 2))
        {
            var name = Words(fact.Name);
            switch (fact.Value.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined: break;
                case JsonValueKind.Object: foreach (var inner in Facts(fact.Value)) yield return inner; break;
                case JsonValueKind.True: yield return name; break;
                case JsonValueKind.False: yield return "not " + name; break;
                case JsonValueKind.Number: yield return $"{name} {fact.Value}{(Amounts.Contains(fact.Name) ? unit : "")}"; break;
                default: yield return fact.Name == "label" ? fact.Value.ToString() : $"{name} {fact.Value}"; break;
            }
        }
    }

    private static readonly HashSet<string> Amounts =
    [
        "gross", "tax", "refunded", "disputed", "confirmedRemedy", "remedy_total", "creatorShare", "payable", "transferred", "writtenOff",
        "platform_fee", "remaining_upper_bound"
    ];

    private static string Words(string name) => string.Concat(name.Select(c =>
        c == '_' ? " " : char.IsUpper(c) ? " " + char.ToLowerInvariant(c) : c.ToString()));

    protected override async Task<List<AdminItem>?> RecordPageAsync(string query, int offset, int take, CancellationToken ct)
    {
        if (query.Split(' ') is not [var product, var resource] || !resource.StartsWith("title-", StringComparison.Ordinal))
            return null;
        RequireBound();
        if (resource.Length != 38 || !resource[6..].All(char.IsAsciiHexDigitLower)) return [];
        var titles = await store.TitleOrders(product, resource, null, offset, take, ct);
        var rows = await Rows(titles, ct);
        // Reuse the actual queue target and revision for a held payment. A title search
        // must not mint a second path to dispatch the same refund.
        var charges = titles.Where(t => t.GetProperty("review").ValueKind == JsonValueKind.True)
            .Select(t => t.GetProperty("reference").GetString()!).ToArray();
        if (charges.Length > 0)
        {
            var payments = (await store.Queue(ct, readiness: true, charges: charges)).EnumerateArray().ToArray();
            var held = (await Rows(payments, ct)).ToDictionary(p => p.Values["target"]);
            for (var index = 0; index < rows.Count; index++)
            {
                var title = rows[index];
                if (held.TryGetValue(title.Values["target"], out var payment))
                {
                    var detail = title.Values["details"] + " · " + payment.Values["details"];
                    payment.Values["details"] = detail.Length > 2000 ? detail[..1999] + "…" : detail;
                    payment.Values["state"] = title.Values["state"];
                    rows[index] = payment;
                }
            }
        }
        return rows;
    }

    private async Task<List<AdminItem>> Rows(JsonElement[] queue, CancellationToken ct)
    {
        var ids = queue.Select(Id).ToArray();
        var aborted = await Ended().Where(d => ids.Contains(d.Target)).GroupBy(d => d.Target)
            .Select(g => new { Key = g.Key, Count = g.Count() }).ToDictionaryAsync(d => d.Key, d => d.Count, ct);
        return queue.Select(item => QueueRow(item, aborted.GetValueOrDefault(Id(item)))).ToList();
    }

    protected override async Task<List<AdminItem>> TargetsAsync(string query, CancellationToken ct)
    {
        RequireBound();
        if (query.StartsWith("loss-", StringComparison.Ordinal))
            return await Rows(await store.TitleOrders(null, null, query[5..], 0, 1, ct), ct);
        var target = query.Length == 64 && query.All(char.IsAsciiHexDigitLower) ? query : null;
        var queue = (await store.Queue(ct, readiness: true, target: target, reference: query)).EnumerateArray().ToArray();
        var rows = await Rows(queue, ct);
        foreach (var kind in new[] { "Order", "Operator audit" })
        {
            var history = kind == "Order" ? await store.OrdersAsync("", MarketStore.OrderList.Everyone, ct,
                order: Guid.TryParseExact(query, "D", out var orderId) ? orderId : null) : await store.Audit(ct);
            foreach (var item in history.EnumerateArray())
            {
                var key = kind == "Order" ? item.GetProperty("id").ToString() : item.GetProperty("reference").ToString();
                var id = CatalogProposal.Digest(new { kind, item });
                rows.Add(Row(id, id, kind, key, "History", Detail(item), [], Named(item)));
            }
        }
        return rows.Where(row => query.Length == 0 || row.Id == query ||
            row.Values["target"].Contains(query, StringComparison.OrdinalIgnoreCase) ||
            row.Values["details"].Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    protected override async Task<bool> IndependentAsync(string? scopeId, string actor, CancellationToken ct)
    {
        if (scopeId?.StartsWith("event-", StringComparison.Ordinal) == true)
        {
            // An uncorrelated event may have acquired an order since the request.
            var row = (await store.Queue(ct, readiness: true, target: scopeId[6..])).EnumerateArray().FirstOrDefault(r => Id(r) == scopeId[6..]);
            if (row.ValueKind != JsonValueKind.Object || row.GetProperty("kind").GetString() != "event") return false;
            scopeId = row.GetProperty("order_id").GetString();
            if (scopeId == null) return !policy.Value.Live;
        }
        if (!Guid.TryParse(scopeId, out var id)) return false;
        var order = await store.OrderAsync(id, ct);
        return order != null && order.Terms.Live == policy.Value.Live && order.Terms.Installation == policy.Value.InstallationId &&
               order.Buyer != actor && order.Seller != actor &&
               (order.Terms.Creator is not { } creator ||
                !await Database.Members.AnyAsync(m => m.AccountId == actor && m.WorkspaceId == creator.WorkspaceId, ct));
    }

    private async Task<AdminItem> Current(JsonElement row, CancellationToken ct)
    {
        var target = Id(row);
        return QueueRow(row, await Ended().CountAsync(d => d.Target == target, ct));
    }

    /// <summary>
    /// How long a decision without an answer blocks its item. Then it can be made again, and does nothing twice: a refund
    /// is only ever what is left of the charge, and every other action looks at Stripe or our records first.
    /// </summary>
    private static readonly TimeSpan Unanswered = TimeSpan.FromMinutes(15);

    /// <summary>Decisions that ended without an effect we know of. Each one gives its item a new revision.</summary>
    private IQueryable<StaffDecision> Ended()
    {
        var since = Now - Unanswered;
        return Database.StaffDecisions.Where(d => d.Resource == "marketplace" && (d.Stage == "aborted" ||
            d.Stage == "dispatch" && d.RecordedAt <= since && !Database.StaffDecisions.Any(done => done.Previous == d.Id)));
    }

    private async Task<JsonElement> Target(string target, string[] staff, CancellationToken ct)
    {
        RequireBound();
        var row = target.StartsWith("loss-", StringComparison.Ordinal)
            ? (await store.TitleOrders(null, null, target[5..], 0, 1, ct)).SingleOrDefault()
            : (await store.Queue(ct, readiness: true, target: target)).EnumerateArray().FirstOrDefault(r => Id(r) == target);
        if (row.ValueKind != JsonValueKind.Object) throw Stale();
        if (row.GetProperty("order_id") is { ValueKind: JsonValueKind.String } id)
        {
            var order = await store.OrderAsync(id.GetGuid(), ct) ?? throw Stale();
            if (order.Terms.Live != policy.Value.Live || order.Terms.Installation != policy.Value.InstallationId ||
                staff.Contains(order.Buyer) || staff.Contains(order.Seller) ||
                order.Terms.Creator is { } creator && await Database.Members.AnyAsync(m =>
                    staff.Contains(m.AccountId) && m.WorkspaceId == creator.WorkspaceId, ct)) throw Denied();
        }
        return row;
    }

    protected override async Task<AdminItem> VerifyAsync(string target, string action, string? value,
        string[] staffIds, CancellationToken ct)
    {
        if (action == "loss")
        {
            if (value?.Split('-', 2) is not ["retired" or "legal", { Length: >= 3 } evidence] ||
                !evidence.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) throw Invalid();
        }
        else if (action != "reconcile" && value != null && !value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) throw Invalid();
        // These locks are held only through the short EF transaction that records the decision.
        // Re-read readiness after waiting for a payment worker or an earlier reviewer to finish.
        var row = await Target(target, staffIds, ct);
        if ((action == "loss") != (row.GetProperty("kind").GetString() == "title")) throw Invalid();
        if (action == "reconcile") Remedy(value, row.GetProperty("payment"));
        var reference = row.GetProperty("reference").GetString()!;
        FormattableString sql = row.GetProperty("kind").GetString() switch
        {
            "event" => $"SELECT FROM market_inbox WHERE event_id={reference} FOR UPDATE",
            "movement" => $"SELECT FROM market_moves WHERE id={Guid.Parse(reference)} FOR UPDATE",
            "payment" or "title" => $"SELECT FROM market_payments WHERE charge={reference} FOR UPDATE",
            "checkout" => $"SELECT FROM market_orders WHERE id={Guid.Parse(reference)} FOR UPDATE",
            "refund-request" => $"SELECT FROM market_audit WHERE action='refund-request' AND reference={reference} FOR UPDATE",
            _ => throw Invalid()
        };
        await ((AccountsDbContext)Database).Database.ExecuteSqlAsync(sql, ct);
        var since = Now - Unanswered;
        if (policy.Value.Live && await Database.StaffDecisions.AnyAsync(d =>
            d.Resource == "marketplace" && d.Target == target && d.Stage == "dispatch" && d.RecordedAt > since &&
            !Database.StaffDecisions.Any(done => done.Previous == d.Id), ct))
            throw Stale();
        return await Current(await Target(target, staffIds, ct), ct);
    }

    protected override async Task ApplyAsync(StaffDecision request, string approver, CancellationToken ct)
    {
        JsonElement row;
        AdminItem item;
        try
        {
            row = await Target(request.Target, MustBeIndependent(approver), ct);
            item = await Current(row, ct);
            if (item.Revision != request.Revision || !item.Actions.Contains(request.Action)) throw Stale();
        }
        catch (DomainException ex)
        {
            throw new NotDispatched(ex);
        }
        var reference = item.Values["target"];
        var payment = request.Action == "loss" ? row : row.GetProperty("payment");
        try
        {
            switch (request.Action)
            {
                case "loss":
                    await store.ReviewLoss(approver, row, request.Value!, stripe, ct);
                    return;
                case "release":
                    await store.ReleasePayment(approver, reference, payment.GetProperty("revision").GetInt32(), request.Reason, ct);
                    return;
                case "refund":
                    await store.RefundPayment(approver, reference, payment.GetProperty("revision").GetInt32(), request.Reason, stripe, ct);
                    return;
                case "reconcile":
                    var (total, evidence) = Remedy(request.Value, payment);
                    await store.ReconcileDispute(approver, reference, payment.GetProperty("revision").GetInt32(),
                        total, evidence, request.Id, stripe, ct);
                    return;
                case "resolve":
                    if (await store.ResolveRefund(approver, reference, request.Reason, ct)) return;
                    break;
                case "retry":
                    if (await store.Requeue(approver, reference, ct)) return;
                    break;
                case "recover":
                    if (await store.RecoverCheckout(approver, Guid.Parse(reference), request.Value!, stripe, ct)) return;
                    break;
                case "confirm":
                    if (await store.ConfirmMovement(approver, Guid.Parse(reference), request.Value!, stripe, ct)) return;
                    break;
                case "check":
                    if (await store.LookUpMovement(approver, Guid.Parse(reference), stripe, ct) is not null) return;
                    break;
            }
        }
        catch (DomainException ex) when (ex.Code is "payment-not-held" or "payment-pending" or "transfer-unconfirmed"
            or "payment-changed" or "payment-refunded" or "refund-refused")
        {
            // MarketStore raises these before any provider operation, or when Stripe has definitely refused it.
            throw new NotDispatched(ex);
        }
        catch (Exception ex) when (request.Action is "check" or "confirm" or "recover" &&
            ex is DomainException or BillingProviderException or InvalidDataException)
        {
            // These only read Stripe, so a mistyped ID or an outage has changed nothing.
            throw new NotDispatched(ex as DomainException ?? DomainException.Conflict("stripe-mismatch",
                "Stripe has nothing with this ID that belongs to this order, or it didn’t answer. Nothing was changed. Check the ID and try again."));
        }
        throw new NotDispatched(Stale());
    }
}
