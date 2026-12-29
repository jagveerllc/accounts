using System.Text.Json;
using Accounts.Application.Common;
using Accounts.Application.Email;
using Accounts.Domain.Accounts;
using Accounts.Domain.Moderation;
using Accounts.Infrastructure.Persistence;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Commerce;

/// <summary>
/// Tells sellers and buyers what an operator decided about their application, listing, order or refund. It is a notice nobody
/// can turn off, and never says who decided. Queued with the decision, once per decision.
/// </summary>
public sealed class MarketplaceNotices(AccountsDbContext db, IOptions<AppOptions> app, TimeProvider time)
{
    public const string Selling = "/marketplace?view=sell";
    public static string Order(Guid id) => "/marketplace?order=" + id.ToString("N");

    /// <param name="product">The app people see as the sender; null for Accounts itself.</param>
    public async Task TellAsync(Guid decision, string account, string? product, string subject, string? text,
        string label, string path, CancellationToken ct)
    {
        var content = new AppEmailContent(subject, text, null, new AppEmailAction(label, app.Value.BuildUrl(path)));
        db.NotificationEmails.Add(NotificationEmail.FromApp(NotificationKind.AppNotice, product ?? ReportCase.EveryProduct, account,
            $"marketplace:{decision:N}", JsonSerializer.Serialize(content), time.GetUtcNow().UtcDateTime));
        await db.SaveChangesAsync(ct);
    }
}
