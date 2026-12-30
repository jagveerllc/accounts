using System.Text.Json;
using Accounts.Application.Catalog;
using Accounts.Application.Common;
using Accounts.Application.Email;
using Accounts.Domain.Accounts;
using Accounts.Domain.Moderation;
using Accounts.Infrastructure.Persistence;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Accounts.Infrastructure.Commerce;

/// <summary>
/// Tells sellers and buyers what an operator decided about their application, listing, order or refund. It is a notice nobody
/// can turn off, and never says who decided. Queued with the decision, once per decision.
/// </summary>
public sealed class MarketplaceNotices(AccountsDbContext db, IOptions<AppOptions> app, TimeProvider time)
{
    public const string Selling = "/marketplace/selling";
    public static string Order(Guid id) => "/marketplace?order=" + id.ToString("N");

    /// <param name="product">The app people see as the sender; null for Accounts itself.</param>
    public async Task TellAsync(Guid decision, string account, string? product, string subject, string? text,
        string label, string path, CancellationToken ct)
    {
        db.NotificationEmails.Add(Notice($"marketplace:{decision:N}", account, product, subject, text, label, path));
        await db.SaveChangesAsync(ct);
    }

    private NotificationEmail Notice(string key, string account, string? product, string subject, string? text,
        string label, string path)
    {
        var content = new AppEmailContent(subject, text, null, new AppEmailAction(label, app.Value.BuildUrl(path)));
        return NotificationEmail.FromApp(NotificationKind.AppNotice, product ?? ReportCase.EveryProduct, account,
            key, JsonSerializer.Serialize(content), time.GetUtcNow().UtcDateTime);
    }

    // Apply owns a short Npgsql transaction. Write the same outbox row on that connection
    // so the journal, the permanent notice marker and delivery work commit together.
    internal async Task QueueRefundAsync(NpgsqlConnection connection, MarketStore.Order order, string charge,
        string transition, CancellationToken ct)
    {
        var offer = order.Terms.Offer;
        var corrected = transition == "corrected";
        var key = $"marketplace:refund:{CatalogProposal.Digest(charge)}:";
        var email = Notice(key + transition, order.Buyer, offer.Product,
            corrected ? $"An update on your refund for “{offer.Label}”" : $"Your payment for “{offer.Label}” is refunded",
            corrected
                ? "The payment provider reversed the full refund we reported earlier. We’re reviewing your payment again. You don’t need to ask again."
                : "It goes back to the card you paid with. Your bank can take 5 to 10 days to show it.",
            "See your order", Order(order.Id));
        await using var cmd = new NpgsqlCommand("""
            -- A delayed delivery retry must not report success after its correction.
            WITH superseded AS (
              UPDATE "NotificationEmails" SET "DroppedAt"=$6,"LastError"='changed-since',"Content"=NULL
              WHERE $7 AND "Product"=$3 AND "IdempotencyKey"=$8 AND "SentAt" IS NULL AND "DroppedAt" IS NULL)
            INSERT INTO "NotificationEmails" ("Kind","AccountId","Product","IdempotencyKey","Content","CreatedAt","NextAttemptAt","Attempts")
            VALUES ($1,$2,$3,$4,$5,$6,$6,0)
            ON CONFLICT ("Product","IdempotencyKey") DO NOTHING
            """, connection);
        cmd.Parameters.AddWithValue(email.Kind.ToString());
        cmd.Parameters.AddWithValue(email.AccountId);
        cmd.Parameters.AddWithValue(email.Product!);
        cmd.Parameters.AddWithValue(email.IdempotencyKey!);
        cmd.Parameters.AddWithValue(email.Content!);
        cmd.Parameters.AddWithValue(email.CreatedAt);
        cmd.Parameters.AddWithValue(corrected);
        cmd.Parameters.AddWithValue(key + "confirmed");
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
