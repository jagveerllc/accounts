using System.Globalization;
using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Administration;
using Accounts.Application.Common;
using Accounts.Application.Email;
using Accounts.Application.Profiles;
using Accounts.Domain.Accounts;
using Accounts.Domain.Moderation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Commerce;

/// <summary>
/// Emails each operator of the creator marketplace once a day while something waits for them in Administration, and again
/// within an hour when an order case or a payment on hold came in since, because those have a deadline. A tax task counts from
/// <see cref="Notice"/> before it is due. Run with the maintenance, so the first one of a day comes soon after the work.
/// </summary>
/// <returns>How many emails were queued.</returns>
public sealed record RemindOperatorsCommand : IRequest<int>
{
    public static readonly TimeSpan Notice = TimeSpan.FromDays(14);
}

public sealed class RemindOperatorsCommandHandler(
    IAccountsDbContext db, IMarketplaceRecords records, IOptions<AdministrationOptions> administration, IOptions<MarketplaceOptions> market,
    IOptions<ProfileSupportOptions> support, TimeProvider time) : IRequestHandler<RemindOperatorsCommand, int>
{
    private const string KeyPrefix = "marketplace-waiting:";

    public async Task<int> Handle(RemindOperatorsCommand request, CancellationToken cancellationToken)
    {
        if (administration.Value is not { Enabled: true, ManageMarketplace: true } settings ||
            await records.WaitingAsync(cancellationToken) is not { } waiting) return 0;
        var now = time.GetUtcNow().UtcDateTime;
        var taxes = await TaxesAsync(DateOnly.FromDateTime(now), cancellationToken);
        var queued = 0;
        foreach (var grant in settings.Grants)
        {
            var items = Items(grant, waiting, taxes).ToList();
            if (items.Count == 0) continue;
            var operatorId = await db.Accounts.Where(a => a.Sub == grant.Subject && a.DeletedAt == null).Select(a => a.Id)
                .SingleOrDefaultAsync(cancellationToken);
            if (operatorId == null) continue;
            var told = await db.NotificationEmails
                .Where(e => e.Product == ReportCase.EveryProduct && e.AccountId == operatorId && e.IdempotencyKey!.StartsWith(KeyPrefix))
                .MaxAsync(e => (DateTime?)e.CreatedAt, cancellationToken);
            if (told?.Date == now.Date && !(waiting.LastUrgent > told)) continue;
            // One an hour at most, also when two servers do this at once.
            var key = $"{KeyPrefix}{now:yyyy-MM-ddTHH}:{operatorId}";
            if (await db.NotificationEmails.AnyAsync(e => e.Product == ReportCase.EveryProduct && e.IdempotencyKey == key, cancellationToken))
                continue;
            var content = new AppEmailContent("Your marketplace has work for you",
                "You get this at most once a day while something waits, and at most once an hour when an order case or a payment on hold comes in.",
                items, support.Value.ConsoleOrigin is { } console ? new AppEmailAction("Open Administration", console) : null);
            db.NotificationEmails.Add(NotificationEmail.FromApp(
                NotificationKind.AppNotice, ReportCase.EveryProduct, operatorId, key, JsonSerializer.Serialize(content), now));
            queued++;
        }
        await db.SaveChangesAsync(cancellationToken);
        return queued;
    }

    private static IEnumerable<AppEmailItem> Items(AdministrationGrant grant, MarketplaceWaiting waiting, List<TaxPeriod> taxes)
    {
        static string Count(int count, string one, string many) => count == 1 ? "1 " + one : count + " " + many;
        if (grant.Allows("remedies.read") && waiting.Cases > 0)
            yield return new(Count(waiting.Cases, "order case", "order cases"), waiting.CaseDue is { } due
                ? "The first one is due " + due.ToString("d MMMM, HH:mm", CultureInfo.InvariantCulture) + " UTC." : null, null);
        if (grant.Allows("marketplace.read") && waiting.Payments > 0)
            yield return new(Count(waiting.Payments, "payment on hold", "payments on hold"), null, null);
        if (grant.Allows("marketplace.read") && waiting.Unsettled > 0)
            yield return new(Count(waiting.Unsettled, "transfer or order without an answer from Stripe", "transfers or orders without an answer from Stripe"), null, null);
        if (grant.Allows("marketplace.read") && waiting.Short > 0)
            yield return new(Count(waiting.Short, "creator’s share", "creators’ shares") + " couldn’t be sent",
                "Your Stripe balance is too low. Add funds in Stripe’s Dashboard. The transfers are tried again every three hours.", null);
        if (grant.Allows("creators.read") && waiting.Applications > 0)
            yield return new(Count(waiting.Applications, "seller application", "seller applications"), null, null);
        if (grant.Allows("creators.read") && waiting.Listings > 0)
            yield return new(Count(waiting.Listings, "new listing or price", "new listings or prices"), null, null);
        if (grant.Allows("taxes.read"))
            foreach (var period in taxes)
                yield return new($"{period.Task.Label}, {period.Name}", "Due " + period.Due.ToString("d MMMM yyyy", CultureInfo.InvariantCulture) + ".", null);
    }

    /// <summary>What is over, not filed and due soon or late, the earliest first.</summary>
    private async Task<List<TaxPeriod>> TaxesAsync(DateOnly today, CancellationToken cancellationToken)
    {
        var open = market.Value.TaxTasks.SelectMany(t => t.Periods(today))
            .Where(p => p.End <= today && p.Due.AddDays(-RemindOperatorsCommand.Notice.Days) <= today).ToList();
        if (open.Count == 0) return open;
        var done = await db.StaffDecisions.Where(d => d.Resource == "taxes" && d.Action == "done" && d.Stage == "approved")
            .Select(d => d.Target).ToListAsync(cancellationToken);
        return open.Where(p => !done.Contains(p.Id)).OrderBy(p => p.Due).Take(10).ToList();
    }
}
