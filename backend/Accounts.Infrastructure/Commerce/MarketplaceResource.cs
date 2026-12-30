using System.Globalization;
using Accounts.Application.Administration;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Application.Commerce;
using Accounts.Domain.Common;
using Accounts.Domain.Entitlements;
using Accounts.Infrastructure.Persistence;
using Accounts.Infrastructure.Stripe;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Commerce;

/// <summary>
/// Every payment with all that belongs to it: the refund request, the buyer's question, the seller's share and what happened.
/// Only operations that the marketplace has, under the pinned policy of this installation. No amount or request of an operator's
/// own reaches Stripe.
/// </summary>
public sealed class MarketplaceResource(AccountsDbContext db, IOptions<AdministrationOptions> options, TimeProvider time,
    IOptions<MarketplaceOptions> policy, MarketStore store, MarketplaceStripe stripe, MarketplaceNotices notices)
    : ReviewedResource(db, options, time, Describe(options.Value.LiveMarketplace))
{
    private const string ToDecide = "records";
    private const string All = "payments";

    private static AdminAction Message(string id, string label, string detail, string? kind = null) => new(id, label, detail,
        RequiresReason: false, Fields: [new("message", "Message to the buyer", "textarea", true, 500)], Kind: kind);

    public static AdminResource Definition { get; } = InOnePlace(Define("marketplace", AdminGroups.Creators, "Payments and refunds",
        "Test mode: no real money moves. Search by order, payment, person or title.",
        [new("name", "Title"), new("state", "Status"), new("amount", "Paid"), new("due", "Due"), new("message", "The buyer wrote"),
            new("happened", "What happened"), new("details", "Details")],
        [new(ToDecide, "To decide", Queue: true), new(All, "All payments")],
        new("refund", "Refund the buyer", "They get back everything that is left of the payment, and lose access to the title.", RequiresReason: false),
        Message("resolve", "Decline the refund", "They get your message by email. The payment continues as usual.", "reject"),
        new("release", "Let the payment continue", "It is no longer on hold, and the seller gets their share as usual.", RequiresReason: false),
        Message("close", "Answer the buyer", "They get your answer by email. If they disagree, they can ask once more."),
        Message("reply", "Send an update first", "They get your message by email. The answer is due 48 hours from now."),
        new("reconcile", "Count a refund and a dispute once",
            "For a payment that was refunded and disputed. Enter how much the buyer got back in all, and the case at Stripe. No money moves.",
            Fields: [new("remedy", "Cents and case ID (2000 case_42)", "text", true, 96)]),
        new("loss", "Hold it because the title is gone",
            "Its creator removed the title for good, or it had to go. The payment is then held for you to refund or continue.",
            Fields: [new("evidence", "New evidence ID (retired-ID or legal-ID)", "text", true, 80)]),
        new("qualify", "Pay out the last share", "The seller stopped selling, and this is less than the minimum payout. It is sent anyway.", RequiresReason: false),
        new("absorb", "Book the share as a loss", "It can’t be taken back from the seller, whose account is gone. Say why in the reason."),
        new("retry", "Try it again", "Reads Stripe’s message again.", RequiresReason: false),
        new("check", "Look it up at Stripe", "Finds out whether the transfer happened.", RequiresReason: false),
        new("confirm", "Enter the transfer", "For a transfer that you found in Stripe’s Dashboard. It is checked there first.", RequiresReason: false,
            Fields: [new("providerId", "ID of the transfer or reversal", "text", true, 255)]),
        new("recover", "Enter the checkout", "For a checkout that you found in Stripe’s Dashboard. It is checked there first.", RequiresReason: false,
            Fields: [new("providerId", "ID of the Checkout Session", "text", true, 255)])));

    // These never move money, or only what an earlier decision and the published terms already settled.
    private static readonly string[] Always = ["approve", "reject", "close", "reply", "qualify", "absorb"];
    private readonly LiveMarketplaceApproval? _approval = options.Value.LiveMarketplace;
    protected override bool Sends(string action) => action is not ("resolve" or "close" or "reply" or "qualify" or "absorb");
    protected override bool Private => true;
    // Not what the buyer wrote, what was answered, or what somebody proposes to answer.
    protected override AdminItem ForParties(AdminItem row) => row with
    {
        Actions = [], ScopeId = null, Values = row.Values.Where(v => v.Key is not ("message" or "details" or "reason")).ToDictionary()
    };
    protected override bool CanPropose(AdministrationGrant grant) =>
        SoleOperator || !policy.Value.Live || !grant.Assigned("marketplace.approve");

    public static AdminResource Describe(LiveMarketplaceApproval? live)
    {
        if (live == null) return Definition;
        if (!live.Valid()) throw new InvalidDataException("Invalid live marketplace approval.");
        return Definition with
        {
            Label = "Payments and refunds (live)",
            Description = $"Real money · {live.InstallationId} · {live.PlatformAccount} · {live.ApprovalId}. Search by order, payment, person or title.",
            Actions = Definition.Actions.Where(a => Always.Contains(a.Id) || live.Actions.Contains(a.Id)).ToArray()
        };
    }

    private void RequireBound()
    {
        var market = policy.Value;
        if (!market.Enabled || market.Live != (_approval != null) || _approval?.Matches(market) == false) throw Denied();
    }

    // ---- What an operator sees ----

    protected override async Task<List<AdminItem>?> PageAsync(string view, string query, int offset, int take, CancellationToken ct) =>
        view is ToDecide or All ? await FindAsync(view == ToDecide, query, offset, take, ct) : null;

    protected override Task<List<AdminItem>> TargetsAsync(string query, CancellationToken ct) => FindAsync(query == "", query, 0, 200, ct);

    private async Task<List<AdminItem>> FindAsync(bool waiting, string query, int offset, int take, CancellationToken ct)
    {
        RequireBound();
        var target = query.Length == 64 && query.All(char.IsAsciiHexDigitLower) ? query : null;
        var found = await store.WorkAsync(waiting && target == null, target == null ? query : "", offset, take, ct, target);
        var ids = found.Select(MarketStore.WorkId).ToArray();
        var ended = await Ended().Where(d => ids.Contains(d.Target)).GroupBy(d => d.Target)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(d => d.Key, d => d.Count, ct);
        return found.Select((item, i) => Show(item, ended.GetValueOrDefault(ids[i]))).ToList();
    }

    private AdminItem Show(MarketStore.WorkItem item, int ended)
    {
        var id = MarketStore.WorkId(item);
        var scope = policy.Value;
        var actions = item.Payment is { } payment ? Offered(payment) : !item.Ready ? [] : item.Kind switch
        {
            "event" => ["retry"], "checkout" => ["recover"], _ => []
        };
        // Whether it waits depends on the time, and isn't what is decided about.
        var revision = CatalogProposal.Digest(new { item = item with { Waits = false, Due = null }, scope.PlatformAccount, scope.InstallationId, scope.Live, ended });
        if (_approval is { } live)
        {
            // Live decisions must have a traceable order so neither side can review its own money. A sole operator may.
            actions = SoleOperator || item.OrderId != null ? actions.Where(a => Always.Contains(a) || live.Actions.Contains(a)).ToArray() : [];
            revision = CatalogProposal.Digest(new { revision, live.ApprovalId, actions = live.Actions.Order(StringComparer.Ordinal) });
        }
        return Row(id, revision, item.Kind, item.Reference, Status(item), Details(item), actions,
            ("name", item.Label ?? (item.Kind == "seller" ? "A new seller" : "A message from Stripe")),
            ("amount", item.Payment is { } paid ? Amount(paid) : ""), ("due", item.Due is { } due ? Time(due) : ""),
            ("message", item.Payment?.Question?.Message ?? "")) with { ScopeId = item.OrderId?.ToString() ?? "event-" + id };
    }

    private static string[] Offered(MarketStore.WorkPayment p)
    {
        if (p.Movement is { } movement) return movement is { Stuck: true, Ready: true } ? ["check", "confirm", .. Reply(p)] : Reply(p);
        if (!p.Settled) return Reply(p);
        var actions = new List<string>();
        if (p.Lost) actions.Add("absorb");
        if (p.Review && p.Creator && p.Disputed > 0) return [.. actions, .. AfterDispute(p), .. Reply(p)];
        if (p.Gross > p.Refunded && (p.Review || p.Question != null && p.Disputed == 0)) actions.Add("refund");
        if (p.AskedAt != null && !p.Guaranteed) actions.Add("resolve");
        if (p.Review && p.AskedAt == null) actions.Add("release");
        if (p.Closing) actions.Add("qualify");
        if (p.Withdrawn) actions.Add("loss");
        // The answer says how it ended, so first the payment has to.
        if (p.Question != null && !p.Review && p.AskedAt == null) actions.Add("close");
        return [.. actions, .. Reply(p)];
    }

    private static string[] Reply(MarketStore.WorkPayment p) => p.Question != null ? ["reply"] : [];

    private static string[] AfterDispute(MarketStore.WorkPayment p)
    {
        if (p.Left == 0) return p.AskedAt != null ? [] : ["release"];
        if (p.AskedAt != null || p.Refunded > 0 && p.RemedyTotal == null) return ["reconcile"];
        return p.Refunded == 0 ? ["release"] : ["reconcile", "release"];
    }

    private static string Status(MarketStore.WorkItem item)
    {
        if (item.Payment is not { } p)
            return item.Kind switch
            {
                "event" => "Couldn’t be read after 20 tries", "checkout" => "Stripe never confirmed this checkout",
                "seller" => "Stripe never confirmed this seller’s account", _ => "Not paid"
            };
        var facts = new List<string>();
        if (p.DisputeDue != null) facts.Add("The buyer’s bank disputes it. Answer in Stripe’s Dashboard");
        else if (p.Pending && p.Disputed > 0) facts.Add("The buyer’s bank is deciding");
        else if (p.Pending || p.Uncertain) facts.Add("Refund sent, Stripe hasn’t confirmed it yet");
        if (p.Movement is { Stuck: true }) facts.Add("Stripe never confirmed a transfer");
        if (p.Settled && p.AskedAt != null) facts.Add(p.Guaranteed ? "Refund asked for in time" : "Refund asked for after the refund period");
        else if (p.Settled && p.Review) facts.Add(p.Lost ? "The seller’s account is gone with this share" : Held(p));
        if (p.Closing) facts.Add("Last share of a seller who stopped");
        if (p.Question is { } question) facts.Add(question.Status == "appealed" ? "The buyer disagrees" : "The buyer needs help");
        if (facts.Count == 0)
            facts.Add(p.Refunded >= p.Gross ? "Refunded" : p.Left == 0 ? "Taken back by the buyer’s bank" : p.Left < p.Gross ? "Refunded in part" : "Paid");
        return string.Join(". ", facts);
    }

    private static string Held(MarketStore.WorkPayment p) => p.Hold switch
    {
        "overlap" => "On hold: bought twice", "country" => "On hold: the card is from another country",
        "delivery" => "On hold: the title is gone", "refused" => "On hold: Stripe refused a transfer",
        "rounding" => "On hold: a rounding difference", "recovery" => "On hold: a refund didn’t go through",
        _ => p.Disputed > 0 ? "On hold: disputed in part" : "On hold: refunded in part"
    };

    private static string Amount(MarketStore.WorkPayment p) => Money(p.Gross, p.Currency) +
        (p.Refunded > 0 ? $", {Money(p.Refunded, p.Currency)} refunded" : "") + (p.Disputed > 0 ? $", {Money(p.Disputed, p.Currency)} disputed" : "");

    private static string Money(long amount, string currency) =>
        currency == "usd" ? Usd(amount) : $"{amount} {currency.ToUpperInvariant()} minor units";

    private static string Time(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string Details(MarketStore.WorkItem item)
    {
        var p = item.Payment;
        return string.Join("\n", new[]
        {
            p is not { Creator: true } ? null : p.Transferred == p.Payable - p.WrittenOff ? $"The seller has their share: {Money(p.Transferred, p.Currency)}" :
                $"The seller’s share: {Money(p.Payable, p.Currency)}, {Money(p.Transferred, p.Currency)} sent",
            item.OrderId is { } order ? $"Order {order}" : null, item.Kind is "payment" or "event" or "seller" ? $"Reference {item.Reference}" : null,
            p?.Movement is { } movement ? $"Transfer {movement.Id}" : null,
            item.Resource != null ? $"{item.Product} {item.Resource}" + (item.Version != null ? $", version {item.Version}" : "") : null,
            item.Seller != null ? $"Seller {item.Seller}" : null, item.Buyer != null ? $"Buyer {item.Buyer}" : null
        }.Where(fact => fact != null));
    }

    protected override async Task AddAsync(IReadOnlyList<AdminItem> page, CancellationToken ct)
    {
        var shown = page.Where(i => i.ScopeId != null).ToArray();
        if (shown.Length == 0) return;
        var history = await store.WorkHistoryAsync(shown.Select(i => i.Values["target"]).Distinct().ToArray(), ct);
        foreach (var item in shown)
        {
            var lines = history[item.Values["target"]].Select(e => (e.At, Text: Told(e))).Where(l => l.Text != null)
                .Select(l => $"{Time(l.At)} {l.Text}").ToList();
            // The newest stay when there is too much for one field.
            while (lines.Sum(l => l.Length + 1) > 2000) lines.RemoveAt(0);
            item.Values["happened"] = string.Join("\n", lines);
        }
    }

    /// <summary>One line of what happened. Null for a step that another line already tells.</summary>
    private string? Told(MarketStore.WorkEvent e)
    {
        var amount = e.Amount is { } cents ? Money(cents, e.Currency!) : "";
        if (e.What.Split(' ') is ["rejected" or "aborted" or "noted", var action] parts)
            return parts[0] == "noted" ? $"Note: {e.Note}" : $"{Label(action)}: " + (parts[0] == "rejected" ? "rejected" : "refused, nothing changed") + With(e.Note);
        // A system's note is a code. An operator's is what they wrote.
        var by = e.Actor is null or "system" ? "" : (SoleOperator ? "" : $" by {e.Actor}") + With(e.Note);
        return e.What switch
        {
            "paid" => $"{amount} paid", "returned" => $"{amount} went back to the buyer", "restored" => $"{amount} came back from the buyer",
            "sent" => $"{amount} sent to the seller", "taken-back" => $"{amount} taken back from the seller",
            "asked" => $"The buyer wrote: {e.Note}", "answered" => $"Answer: {e.Note}",
            "refund-request" => "The buyer asked for a refund", "refund-payment" => "Refund sent to Stripe" + by,
            "resolve-refund" => "Refund declined" + by, "release-payment" => "Hold ended" + by,
            "refund-reopened" => "The refund didn’t go through, so it waits again", "review-recovery" => "Put on hold",
            "retry-recovery" => "Hold ended: the seller has enough to take their share back", "delivery-review" => "Put on hold: the title is gone" + by,
            "reconcile-dispute" => "Refund and dispute counted once", "absorb-loss" or "write-off" => "Share booked as a loss" + by,
            "undo-write-off" => "Loss taken back", "qualify-payout" => "Last share released" + by,
            "reconcile-transfer" => "Stripe never confirmed a transfer", "confirm-transfer" => "Transfer confirmed" + by,
            "transfer-missing" => "The transfer never happened" + by, "retry-event" => "Stripe’s message tried again" + by,
            "cancel-membership" => "The buyer ended the membership", "confirm-session" => "Checkout confirmed" + by,
            // Beside "review-recovery" and "confirm-session".
            "reversal-refused" or "resolve-session" => null,
            _ => e.What.Replace('-', ' ') + by
        };
        static string With(string? note) => string.IsNullOrEmpty(note) ? "" : ": " + note;
    }

    // ---- What an operator decides ----

    /// <summary>
    /// How long a decision without an answer blocks its item. Then it can be made again, and does nothing twice: a refund
    /// is only ever what is left of the charge, and every other action looks at Stripe or our records first.
    /// </summary>
    private static readonly TimeSpan Unanswered = TimeSpan.FromMinutes(15);

    /// <summary>Decisions that ended without an effect we know of. Each one gives its item a new revision.</summary>
    private IQueryable<StaffDecision> Ended()
    {
        var since = Now - Unanswered;
        return db.StaffDecisions.Where(d => d.Resource == "marketplace" && (d.Stage == "aborted" || d.Stage == "dispatch" && d.RecordedAt <= since));
    }

    /// <summary>
    /// Whether an order is of this installation, and <paramref name="actor"/> has no part in it: they aren't its buyer or seller, not
    /// of the seller's workspace, and didn't give the answer that the buyer disagrees with.
    /// </summary>
    private Task<bool> IndependentAsync(Guid order, string? actor, CancellationToken ct) => db.Database.SqlQuery<bool>($"""
        SELECT EXISTS(SELECT FROM market_orders o LEFT JOIN market_support_cases c ON c.order_id=o.id AND c.due_at IS NOT NULL AND c.appealed_at IS NOT NULL
            WHERE o.id={order} AND (o.terms->>'live')::boolean={policy.Value.Live} AND o.terms->>'installation'={policy.Value.InstallationId}
              AND ({actor}::text IS NULL OR o.seller<>{actor} AND o.buyer<>{actor}
                AND NOT EXISTS(SELECT FROM "WorkspaceMembers" m WHERE m."AccountId"={actor} AND m."WorkspaceId"=o.terms->'creator'->>'workspaceId')
                AND NOT EXISTS(SELECT FROM market_support_history h WHERE h.order_id=c.order_id AND h.status='resolved'
                  AND (h.responder={actor} OR h.approver={actor})))) AS "Value"
        """).SingleAsync(ct);

    protected override async Task<bool> IndependentAsync(string? scopeId, string actor, CancellationToken ct)
    {
        if (scopeId?.StartsWith("event-", StringComparison.Ordinal) == true)
        {
            // An uncorrelated event may have acquired an order since the request.
            if ((await store.WorkAsync(false, "", 0, 1, ct, scopeId[6..])).SingleOrDefault() is not { Kind: "event" } item) return false;
            if (item.OrderId is not { } order) return !policy.Value.Live;
            scopeId = order.ToString();
        }
        return Guid.TryParse(scopeId, out var id) && await IndependentAsync(id, actor, ct);
    }

    private async Task<MarketStore.WorkItem> Target(string target, string[] staff, CancellationToken ct)
    {
        RequireBound();
        var item = (await store.WorkAsync(false, "", 0, 1, ct, target)).SingleOrDefault() ?? throw Stale();
        if (item.OrderId is { } order)
            foreach (var actor in staff.DefaultIfEmpty(null))
                if (!await IndependentAsync(order, actor, ct)) throw Denied();
        return item;
    }

    private async Task<AdminItem> Current(MarketStore.WorkItem item, CancellationToken ct)
    {
        var target = MarketStore.WorkId(item);
        return Show(item, await Ended().CountAsync(d => d.Target == target, ct));
    }

    // The evidence reference is opaque. No customer details or documents enter the operator queue.
    private static (long Total, string Evidence) Remedy(string? value, MarketStore.WorkPayment? payment)
    {
        if (payment == null || value?.Split(' ') is not [var cents, var evidence] ||
            !long.TryParse(cents, NumberStyles.None, CultureInfo.InvariantCulture, out var total) || !Evidence(evidence, 80) ||
            total < Math.Max(payment.Refunded, payment.Disputed) || total > payment.Gross || total - payment.Disputed > payment.Refunded)
            throw Invalid();
        return (total, evidence);
    }

    private static bool Evidence(string id, int longest) =>
        id.Length >= 3 && id.Length <= longest && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    protected override async Task<AdminItem> VerifyAsync(string target, string action, string? value,
        string[] staffIds, CancellationToken ct)
    {
        var item = await Target(target, staffIds, ct);
        var valid = action switch
        {
            "loss" => value?.Split('-', 2) is ["retired" or "legal", { } evidence] && Evidence(evidence, 80),
            "reconcile" => Remedy(value, item.Payment).Total > 0,
            "confirm" or "recover" => value?.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') == true,
            "resolve" or "close" or "reply" => item.OrderId != null && !string.IsNullOrWhiteSpace(value),
            _ => value == null
        };
        if (!valid) throw Invalid();
        // These locks are held only through the short EF transaction that records the decision. Every other writer takes them in this
        // order. Re-read after waiting for a payment worker or an earlier reviewer to finish.
        var order = item.OrderId ?? Guid.Empty;
        FormattableString sql = (item.Kind, action) switch
        {
            ("event", _) => $"SELECT FROM market_inbox WHERE event_id={item.Reference} FOR UPDATE",
            ("checkout", _) => $"SELECT FROM market_orders WHERE id={order} FOR UPDATE",
            ("payment", "check" or "confirm") => $"SELECT FROM market_moves WHERE id={item.Payment?.Movement?.Id ?? Guid.Empty} FOR UPDATE",
            ("payment", "resolve" or "close" or "reply") => $"""
                SELECT FROM market_payments WHERE order_id={order} ORDER BY charge FOR UPDATE;
                SELECT FROM market_support_cases WHERE order_id={order} FOR UPDATE
                """,
            ("payment", "qualify") => $"""
                SELECT FROM market_seller_applications WHERE account_id={item.Seller} FOR UPDATE;
                SELECT FROM market_payments WHERE charge={item.Reference} FOR UPDATE
                """,
            ("payment", _) => $"SELECT FROM market_payments WHERE charge={item.Reference} FOR UPDATE",
            _ => throw Invalid()
        };
        await db.Database.ExecuteSqlAsync(sql, ct);
        var since = Now - Unanswered;
        if (policy.Value.Live && await db.StaffDecisions.AnyAsync(d =>
            d.Resource == "marketplace" && d.Target == target && d.Stage == "dispatch" && d.RecordedAt > since, ct))
            throw Stale();
        return await Current(await Target(target, staffIds, ct), ct);
    }

    protected override async Task ApplyAsync(StaffDecision request, string approver, CancellationToken ct)
    {
        MarketStore.WorkItem item;
        try
        {
            item = await Target(request.Target, MustBeIndependent(approver), ct);
            if (await Current(item, ct) is var row && (row.Revision != request.Revision || !row.Actions.Contains(request.Action))) throw Stale();
        }
        catch (DomainException ex) when (Sends(request.Action))
        {
            throw new NotDispatched(ex);
        }
        if (Sends(request.Action)) await SendAsync(request, item, approver, ct);
        else await RecordAsync(request, item, approver, ct);
    }

    private async Task SendAsync(StaffDecision request, MarketStore.WorkItem item, string approver, CancellationToken ct)
    {
        var (reference, revision, movement) = (item.Reference, item.Payment?.Revision ?? 0, item.Payment?.Movement?.Id ?? Guid.Empty);
        try
        {
            switch (request.Action)
            {
                case "loss":
                    await store.ReviewLoss(approver, item, request.Value!, stripe, ct);
                    return;
                case "release":
                    await store.ReleasePayment(approver, reference, revision, request.Reason, ct);
                    return;
                case "refund":
                    await store.RefundPayment(approver, reference, revision, request.Reason, stripe, ct);
                    return;
                case "reconcile":
                    var (total, evidence) = Remedy(request.Value, item.Payment);
                    await store.ReconcileDispute(approver, reference, revision, total, evidence, request.Id, stripe, ct);
                    return;
                case "retry":
                    if (await store.Requeue(approver, reference, ct)) return;
                    break;
                case "recover":
                    if (await store.RecoverCheckout(approver, item.OrderId!.Value, request.Value!, stripe, ct)) return;
                    break;
                case "confirm":
                    if (await store.ConfirmMovement(approver, movement, request.Value!, stripe, ct)) return;
                    break;
                case "check":
                    if (await store.LookUpMovement(approver, movement, stripe, ct) is not null) return;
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

    private sealed record Answered(string Buyer, string Product, string Label, string? Status);

    /// <summary>What only our own records need, in the transaction of the decision and under its locks.</summary>
    private async Task RecordAsync(StaffDecision request, MarketStore.WorkItem item, string approver, CancellationToken ct)
    {
        var (charge, revision) = (item.Reference, item.Payment!.Revision);
        if (request.Action is "qualify" or "absorb")
        {
            // Reuse written_off so that a later provider correction can unwind the loss.
            FormattableString qualify = $"""
                WITH due AS (UPDATE market_payments SET payout_qualified_at=now(),retry_at=now(),revision=revision+1
                  WHERE charge={charge} AND revision={revision} RETURNING charge)
                INSERT INTO market_audit(actor,action,reference,note) SELECT {approver},'qualify-payout',charge,{request.Reason} FROM due
                """;
            FormattableString absorb = $"""
                WITH loss AS (UPDATE market_payments SET written_off=payable-transferred,review=false,hold=NULL,review_since=NULL,revision=revision+1
                  WHERE charge={charge} AND revision={revision} RETURNING charge,currency,written_off,revision
                ), journal AS (
                  INSERT INTO market_journal(reference,charge,currency,cash,seller,operator_fee,taxes)
                  SELECT 'writeoff:'||charge||':'||revision,charge,currency,0,written_off,-written_off,0 FROM loss)
                INSERT INTO market_audit(actor,action,reference,note) SELECT {approver},'absorb-loss',charge,{request.Reason} FROM loss
                """;
            if (await db.Database.ExecuteSqlAsync(request.Action == "qualify" ? qualify : absorb, ct) != 1) throw Stale();
            return;
        }
        var (declined, update, order) = (request.Action == "resolve", request.Action == "reply", item.OrderId!.Value);
        // A declined request is over: the payment goes on, unless something else holds it.
        if (declined && await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH decided AS (UPDATE market_payments SET refund_requested_at=NULL,revision=revision+1,retry_at=now(),
                review=review AND (hold IS NOT NULL OR refunded>0 OR disputed>0),released=released OR hold IS NULL AND refunded=0 AND disputed=0,
                review_since=CASE WHEN hold IS NOT NULL OR refunded>0 OR disputed>0 THEN review_since END
              WHERE charge={charge} AND revision={revision} RETURNING charge)
            INSERT INTO market_audit(actor,action,reference,note) SELECT {approver},'resolve-refund',charge,{request.Value} FROM decided
            """, ct) != 1) throw Stale();
        var answered = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE market_support_cases SET revision=revision+1,updated_at=now(),response={request.Value},owner_id={request.ActorId},
              responder=CASE WHEN {update} THEN responder ELSE {request.ActorId} END,approver=CASE WHEN {update} THEN approver ELSE {approver} END,
              status=CASE WHEN {update} THEN 'escalated' WHEN appealed_at IS NULL THEN 'resolved' ELSE 'final' END,
              due_at=CASE WHEN {update} THEN now()+interval '48 hours' END
            WHERE order_id={order} AND due_at IS NOT NULL
            """, ct);
        if (answered != 1 && !declined) throw Stale();
        var told = await db.Database.SqlQuery<Answered>($"""
            SELECT o.buyer AS "Buyer",o.product AS "Product",o.terms->'offer'->>'label' AS "Label",c.status AS "Status"
            FROM market_orders o LEFT JOIN market_support_cases c ON c.order_id=o.id WHERE o.id={order}
            """).SingleAsync(ct);
        await notices.TellAsync(request.Id, told.Buyer, told.Product, declined ? $"About your refund for “{told.Label}”" :
                update ? $"News about your order “{told.Label}”" : $"The answer about your order “{told.Label}”",
            request.Value + (update || told.Status == "final" ? "" : "\n\nIf you disagree, you can write to us once more from the order."),
            "See your order", MarketplaceNotices.Order(order), ct);
    }
}
