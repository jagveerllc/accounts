using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Accounts.Infrastructure.Stripe;

/// <summary>Provider-signed minor units. Cash impact in the settlement currency is Amount minus Fee.</summary>
public sealed record BalanceAdjustment(string Id, string Currency, long Amount, long Fee, decimal? ExchangeRate);

public sealed partial class MarketplaceStripe
{
    /// <summary>
    /// Stripe books a debit and sometimes a separate credit for the same refund or dispute.
    /// Keep every distinct posting, including failed refunds and won disputes, regardless of the current status.
    /// </summary>
    public Task<IReadOnlyList<BalanceAdjustment>> Adjustments(string charge, CancellationToken ct) =>
        Adjustments(charge, ct, null);

    // Access and the balance journal must use the same provider snapshot for each dispute.
    private async Task<IReadOnlyList<BalanceAdjustment>> Adjustments(string charge, CancellationToken ct,
        Action<JsonElement>? observeDispute, Action<JsonElement>? observeRefund = null)
    {
        var postings = new Dictionary<string, BalanceAdjustment>(StringComparer.Ordinal);
        await foreach (var refund in ChargeObjects("refunds", charge, ct))
        {
            observeRefund?.Invoke(refund);
            if (refund.TryGetProperty("balance_transaction", out var debit) && debit.ValueKind != JsonValueKind.Null)
                await Record(debit);
            else if (Text(refund, "status") == "succeeded")
                throw new InvalidDataException("Waiting for a refund balance transaction.");
            if (refund.TryGetProperty("failure_balance_transaction", out var credit) && credit.ValueKind != JsonValueKind.Null)
                await Record(credit);
        }
        await foreach (var dispute in ChargeObjects("disputes", charge, ct))
        {
            observeDispute?.Invoke(dispute);
            foreach (var posting in dispute.GetProperty("balance_transactions").EnumerateArray())
                await Record(posting);
        }
        return postings.Values.ToArray();

        async Task Record(JsonElement entry)
        {
            if (entry.ValueKind == JsonValueKind.String)
            {
                var reference = PathId(entry.GetString()!);
                entry = await Request("v1/balance_transactions/" + reference, ct);
                if (Text(entry, "id") != reference)
                    throw new InvalidDataException("Balance transaction identity mismatch.");
            }
            var id = PathId(Text(entry, "id") ?? throw new InvalidDataException("Missing balance transaction ID."));
            var currency = Text(entry, "currency");
            if (currency is not { Length: 3 } || !currency.All(char.IsAsciiLetterLower))
                throw new InvalidDataException("Missing adjustment currency.");
            var amount = entry.GetProperty("amount").GetInt64();
            var fee = entry.GetProperty("fee").GetInt64();
            if (entry.TryGetProperty("net", out var net) && net.GetInt64() != checked(amount - fee))
                throw new InvalidDataException("Unbalanced provider adjustment.");
            var adjustment = new BalanceAdjustment(id, currency, amount, fee,
                entry.TryGetProperty("exchange_rate", out var rate) && rate.ValueKind == JsonValueKind.Number
                    ? rate.GetDecimal() : null);
            if (!postings.TryAdd(id, adjustment) && postings[id] != adjustment)
                throw new InvalidDataException("Inconsistent balance transaction snapshots.");
        }
    }

    private async IAsyncEnumerable<JsonElement> ChargeObjects(string resource, string charge,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var url = $"v1/{resource}?charge={PathId(charge)}&limit=100";
        if (resource == "refunds")
            url += "&expand[]=data.balance_transaction&expand[]=data.failure_balance_transaction";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var next = url;
        while (true)
        {
            var page = await Request(next, ct);
            string? last = null;
            foreach (var item in page.GetProperty("data").EnumerateArray())
            {
                if (Text(item, "charge") != charge)
                    throw new InvalidDataException("Adjustment does not belong to this charge.");
                last = PathId(Text(item, "id") ?? throw new InvalidDataException("Missing adjustment identifier."));
                if (!seen.Add(last)) throw new InvalidDataException("Repeated adjustment identifier.");
                yield return item;
            }
            if (!page.GetProperty("has_more").GetBoolean()) yield break;
            if (last == null)
                throw new InvalidDataException("Adjustment pagination stalled.");
            next = url + "&starting_after=" + PathId(last);
        }
    }
}
