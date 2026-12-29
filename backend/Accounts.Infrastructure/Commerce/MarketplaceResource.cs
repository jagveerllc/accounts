using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Administration;
using Accounts.Application.Catalog;
using Accounts.Application.Commerce;
using Accounts.Domain.Entitlements;
using Accounts.Infrastructure.Stripe;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Commerce;

/// <summary>Only the existing, test-mode marketplace operations. No arbitrary provider request or amount.</summary>
public sealed class MarketplaceResource(IAccountsDbContext db, IOptions<AdministrationOptions> options, TimeProvider time,
    IOptions<MarketplaceOptions> policy, MarketStore store, MarketplaceStripe stripe)
    : ReviewedResource(db, options, time, Definition)
{
    public static AdminResource Definition { get; } = Define("marketplace", "Marketplace review",
        "Test mode only. Propose repairs or payment decisions for independent approval. Search the queue, orders and audit by reference.",
        new("release", "Request release", "Settle a held payment at the reviewed totals."),
        new("refund", "Request refund", "Refund the remaining balance of a held charge."),
        new("resolve", "Resolve refund request", "Close a buyer request after review. No money is moved."),
        new("retry", "Retry event", "Requeue a failed marketplace event."),
        new("recover", "Recover checkout", "Verify a missing checkout against the existing order.",
            Fields: [new("providerId", "Verified Checkout Session ID", "text", true, 255)]),
        new("check", "Check transfer", "Look up an uncertain movement at the provider."),
        new("confirm", "Confirm transfer", "Verify evidence for the original transfer or reversal.",
            Fields: [new("providerId", "Verified movement ID", "text", true, 255)]));

    protected override bool External => true;
    private void RequireTest()
    {
        if (policy.Value is not { Live: false, Enabled: true }) throw Denied();
    }

    private static string Id(JsonElement item) =>
        CatalogProposal.Digest(new { kind = item.GetProperty("kind").GetString(), reference = item.GetProperty("reference").GetString() });

    private AdminItem QueueRow(JsonElement item)
    {
        var kind = item.GetProperty("kind").GetString()!;
        var payment = item.GetProperty("payment");
        string[] operations = kind switch
        {
            "payment" when payment.GetProperty("reason").GetString() != "pending" =>
                payment.GetProperty("gross").GetInt64() > payment.GetProperty("refunded").GetInt64()
                    ? ["refund", "release"] : ["release"],
            "movement" => ["check", "confirm"],
            "checkout" => ["recover"],
            "event" => ["retry"],
            "refund-request" => ["resolve"],
            _ => []
        };
        var scope = policy.Value;
        var revision = CatalogProposal.Digest(new { item, scope.PlatformAccount, scope.InstallationId, scope.Live });
        return Row(Id(item), revision, kind, item.GetProperty("reference").GetString()!, "Pending", Detail(item), operations);
    }

    private static string Detail(JsonElement item)
    {
        var text = JsonSerializer.Serialize(item);
        return text.Length > 2000 ? text[..1999] + "…" : text;
    }

    protected override async Task<List<AdminItem>> TargetsAsync(string query, CancellationToken ct)
    {
        RequireTest();
        var rows = (await store.Queue(ct)).EnumerateArray().Select(QueueRow).ToList();
        foreach (var kind in new[] { "Order", "Operator audit" })
        {
            var history = kind == "Order" ? await store.History("", true, ct) : await store.Audit(ct);
            foreach (var item in history.EnumerateArray())
            {
                var key = kind == "Order" ? item.GetProperty("id").ToString() : item.GetProperty("reference").ToString();
                var id = CatalogProposal.Digest(new { kind, item });
                rows.Add(Row(id, id, kind, key, "History", Detail(item), []));
            }
        }
        return rows.Where(row => query.Length == 0 || row.Id == query ||
            row.Values["target"].Contains(query, StringComparison.OrdinalIgnoreCase) ||
            row.Values["details"].Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private async Task<JsonElement> Target(string target, string[] staff, CancellationToken ct)
    {
        RequireTest();
        var row = (await store.Queue(ct)).EnumerateArray().FirstOrDefault(r => Id(r) == target);
        if (row.ValueKind != JsonValueKind.Object) throw Stale();
        if (row.GetProperty("order_id") is { ValueKind: JsonValueKind.String } id)
        {
            var order = await store.OrderAsync(id.GetGuid(), ct) ?? throw Stale();
            if (order.Terms.Live || order.Terms.Installation != policy.Value.InstallationId ||
                staff.Contains(order.Buyer) || staff.Contains(order.Seller)) throw Denied();
        }
        return row;
    }

    protected override async Task<AdminItem> VerifyAsync(string target, string action, string? value,
        string[] staffIds, CancellationToken ct)
    {
        if (value != null && !value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) throw Invalid();
        return QueueRow(await Target(target, staffIds, ct));
    }

    protected override async Task ApplyAsync(StaffDecision request, string approver, CancellationToken ct)
    {
        var row = await Target(request.Target, [approver], ct);
        var item = QueueRow(row);
        if (item.Revision != request.Revision || !item.Actions.Contains(request.Action)) throw Stale();
        var reference = item.Values["target"];
        var payment = row.GetProperty("payment");
        switch (request.Action)
        {
            case "release":
                await store.ReleasePayment(approver, reference, payment.GetProperty("revision").GetInt32(), request.Reason, ct);
                return;
            case "refund":
                await store.RefundPayment(approver, reference, payment.GetProperty("revision").GetInt32(), request.Reason, stripe, ct);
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
        throw Stale();
    }
}
