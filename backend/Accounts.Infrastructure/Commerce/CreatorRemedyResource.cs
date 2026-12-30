using Accounts.Application.Administration;
using Accounts.Application.Catalog;
using Accounts.Domain.Entitlements;
using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Commerce;

/// <summary>Order support can publish a reviewed answer but cannot issue a credit or release a hold.</summary>
public sealed class CreatorRemedyResource(AccountsDbContext db, IOptions<AdministrationOptions> administration, TimeProvider clock,
    MarketplaceNotices notices) : ReviewedResource(db, administration, clock, Definition)
{
    public static AdminResource Definition { get; } = Define("remedies", AdminGroups.Creators, "Buyers who need help",
        "Open cases by deadline. Search an order ID for a closed one. Keep evidence in the reason: the buyer doesn’t see it.",
        [new("target", "Title"), new("kind", "About"), new("due", "Due"), new("state", "Status"), new("payment", "Payment"), new("details", "Messages")],
        [new("records", "Open", Queue: true)],
        new AdminAction("respond", "Send update and escalate", "Take ownership and tell the buyer what will happen next. Follow up within 48 hours.",
            RequiresReason: false,
            Fields: [new("response", "Message to buyer", "text", true, 240)]),
        new AdminAction("resolve", "Send decision and close", "Explain the outcome to the buyer after all payment holds are cleared. An appeal decision is final.",
            RequiresReason: false,
            Fields: [new("response", "Message to buyer", "text", true, 240)]));

    protected override bool RequiresIndependentReader => true;

    protected override async Task<bool> IndependentAsync(string? scopeId, string actor, CancellationToken ct) =>
        Guid.TryParseExact(scopeId, "D", out var order) && await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS(
                SELECT FROM market_orders o JOIN market_support_cases c ON c.order_id=o.id
                WHERE o.id={order} AND o.seller<>{actor} AND o.buyer<>{actor}
                  AND o.terms->'creator'->>'workspaceId' IS NOT NULL
                  AND NOT EXISTS(SELECT FROM "WorkspaceMembers" m WHERE m."AccountId"={actor}
                    AND m."WorkspaceId"=o.terms->'creator'->>'workspaceId')
                  -- The challenged decision survives later updates, including a reversal after final review.
                  AND (c.appealed_at IS NULL OR NOT EXISTS(
                    SELECT FROM market_support_history h WHERE h.order_id=c.order_id AND h.status='resolved'
                      AND (h.responder={actor} OR h.approver={actor})))
            ) AS "Value"
            """).SingleAsync(ct);

    private sealed record Case(Guid Id, string Label, string Reason, string Message, string Status, int Revision, DateTime? Due,
        string? Owner, string? Response, bool Appealed, string? Complaint, string? Decision, string Payments,
        long Gross, long Refunded, long Disputed, long Remaining, bool Uncertain,
        bool Requested, bool Guaranteed, bool Pending, bool Held);

    protected override async Task<List<AdminItem>> TargetsAsync(string query, CancellationToken ct)
    {
        // Distinct credits can overlap. Until reconciliation, subtract only the larger amount
        // per charge, never both. Include every payment revision in the approval fingerprint.
        var rows = await db.Database.SqlQuery<Case>($"""
            SELECT c.order_id AS "Id",coalesce(o.terms->'offer'->>'label','') AS "Label",c.reason AS "Reason",c.message AS "Message",c.status AS "Status",
              c.revision AS "Revision",c.due_at AS "Due",c.owner_id AS "Owner",c.response AS "Response",
              c.appealed_at IS NOT NULL AS "Appealed",
              original.message AS "Complaint",original.response AS "Decision",
              string_agg(p.charge||':'||p.revision,',' ORDER BY p.charge) AS "Payments",
              sum(p.gross)::bigint AS "Gross",sum(p.refunded)::bigint AS "Refunded",
              sum(p.disputed)::bigint AS "Disputed",
              sum(greatest(0,p.gross-greatest(p.refunded,p.disputed,p.remedy_total)))::bigint AS "Remaining",
              bool_or(p.refunded>0 AND p.disputed>0 AND greatest(p.refunded,p.disputed)<p.gross
                  AND p.remedy_total IS NULL) AS "Uncertain",
              bool_or(p.refund_requested_at IS NOT NULL) AS "Requested",
              bool_or(p.guaranteed_refund) AS "Guaranteed",bool_or(p.pending) AS "Pending",
              bool_or(p.review OR p.hold IS NOT NULL OR EXISTS(
                SELECT FROM market_moves m WHERE m.charge=p.charge AND (m.provider_id IS NULL OR m.review))) AS "Held"
            FROM market_support_cases c JOIN market_orders o ON o.id=c.order_id
            JOIN market_payments p ON p.order_id=c.order_id
            LEFT JOIN LATERAL (
                SELECT h.message,h.response FROM market_support_history h
                WHERE c.appealed_at IS NOT NULL AND h.order_id=c.order_id AND h.status='resolved'
                ORDER BY h.revision DESC LIMIT 1
            ) original ON true
            WHERE o.terms ? 'creator' AND (({query}='' AND c.due_at IS NOT NULL) OR c.order_id::text={query})
            GROUP BY c.order_id,o.id,original.message,original.response ORDER BY c.due_at,c.order_id LIMIT 200
            """).ToListAsync(ct);
        var now = Now;
        return rows.Select(c =>
        {
            var blocked = c.Pending || c.Held || c.Requested || c.Guaranteed || c.Uncertain;
            var next = c.Due == null ? "Closed." : blocked ? "Check the Marketplace payment queue before closing." :
                c.Appealed ? "Review the appeal and explain the final decision." : "Check delivery and explain the decision.";
            var state = (c.Due < now ? "Overdue · " : "") + $"{c.Status} · Owner {c.Owner ?? "Support team"} · " + next;
            var payment = string.Join(" · ", new[]
            {
                Usd(c.Gross) + " paid", c.Refunded > 0 ? Usd(c.Refunded) + " refunded" : "", c.Disputed > 0 ? Usd(c.Disputed) + " disputed" : "",
                (c.Uncertain ? "at most " : "") + Usd(c.Remaining) + " left", c.Pending ? "not settled yet" : "", c.Held ? "held for review" : "",
                c.Requested ? "refund requested" : "", c.Guaranteed ? "refund guaranteed" : ""
            }.Where(fact => fact != ""));
            // Details have 2,000 characters with the proposed reply: room for both 500-character messages and each 240-character answer.
            var details = (c.Appealed ? $"Complaint: {c.Complaint}\nDecision: {c.Decision}\nAppeal: {c.Message}" : $"Case: {c.Message}") +
                (c.Response == null || c.Response == c.Decision ? "" : $"\nUpdate: {c.Response}");
            var missingDecision = c.Appealed && (c.Complaint == null || c.Decision == null);
            return Row(c.Id.ToString(), CatalogProposal.Digest(c), c.Reason, c.Label, state, details,
                c.Due == null || missingDecision ? [] : blocked ? ["respond"] : ["respond", "resolve"],
                ("due", c.Due is { } due ? $"{due:O}" : ""), ("payment", payment)) with { ScopeId = c.Id.ToString() };
        }).ToList();
    }

    protected override async Task<AdminItem> VerifyAsync(string target, string action, string? value,
        string[] staffIds, CancellationToken ct)
    {
        if (action is not ("respond" or "resolve") || string.IsNullOrWhiteSpace(value) ||
            !Guid.TryParseExact(target, "D", out var id)) throw Invalid();
        // Match the payment trigger's lock order. Re-read the aggregate under the locks.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT FROM market_payments WHERE order_id={id} ORDER BY charge FOR UPDATE;
            SELECT FROM market_support_cases WHERE order_id={id} FOR UPDATE
            """, ct);
        var item = (await TargetsAsync(target, ct)).SingleOrDefault() ?? throw Stale();
        foreach (var staff in staffIds)
            if (!await IndependentAsync(item.ScopeId, staff, ct)) throw Denied();
        return item;
    }

    protected override async Task ApplyAsync(StaffDecision request, string approver, CancellationToken ct)
    {
        var close = request.Action == "resolve";
        var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE market_support_cases SET revision=revision+1,updated_at=now(),
              response={request.Value},owner_id={request.ActorId},
              responder=CASE WHEN {close} THEN {request.ActorId} ELSE responder END,
              approver=CASE WHEN {close} THEN {approver} ELSE approver END,
              status=CASE WHEN NOT {close} THEN 'escalated'
                WHEN appealed_at IS NULL THEN 'resolved' ELSE 'final' END,
              due_at=CASE WHEN NOT {close} THEN now()+interval '48 hours' END
            WHERE order_id={Guid.Parse(request.Target)} AND due_at IS NOT NULL
            """, ct);
        if (affected != 1) throw Stale();
        var order = await db.Database.SqlQuery<Ordered>($"""
            SELECT o.buyer AS "Buyer",o.product AS "Product",o.terms->'offer'->>'label' AS "Label",c.status AS "Status"
            FROM market_orders o JOIN market_support_cases c ON c.order_id=o.id WHERE o.id={Guid.Parse(request.Target)}
            """).SingleAsync(ct);
        await notices.TellAsync(request.Id, order.Buyer, order.Product, close ? $"The decision on your order “{order.Label}”"
                : $"News about your order “{order.Label}”",
            request.Value + (order.Status == "resolved" ? "\n\nIf you disagree, you can appeal once from the order." : ""),
            "See your order", MarketplaceNotices.Order(Guid.Parse(request.Target)), ct);
    }

    private sealed record Ordered(string Buyer, string Product, string Label, string Status);
}
