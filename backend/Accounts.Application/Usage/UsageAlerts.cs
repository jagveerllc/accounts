using Accounts.Application.Abstractions;
using Accounts.Application.ClaimSync;
using Accounts.Application.Common;
using Accounts.Application.Email;
using Accounts.Domain.Common;
using Accounts.Domain.Usage;
using Accounts.Domain.Workspaces;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Usage;

/// <summary>
/// Records usage alerts (<see cref="UsageAlert"/>) when a charge passes 50 %, 80 % or 100 % of the period's included
/// usage or of the on-demand spend limit, whoever wants them: the worker sends each to the people who do. Called under the ledger lock, in the charge's transaction, with the ledger's
/// values from just before the charge.
/// </summary>
public static class UsageAlertRecorder
{
    public readonly record struct Before(long IncludedUsedMicros, long OnDemandBilledMicros);

    public static Before Snapshot(WorkspaceLedger ledger) => new(ledger.IncludedUsedMicros, ledger.OnDemandBilledMicros);

    public static async Task RecordAsync(
        IAccountsDbContext db, WorkspaceLedger ledger, Before before, UsagePeriod period, long? spendLimitMicros, DateTime now,
        CancellationToken cancellationToken)
    {
        // An unpaid period caps the grant at what is used, which isn't the plan running out.
        if (ledger.IncludedCapMicros is null)
            await RecordAsync(db, ledger.WorkspaceId, period, UsageAlertKind.IncludedUsage,
                before.IncludedUsedMicros, ledger.IncludedUsedMicros, ledger.EffectiveGrantMicros, now, cancellationToken);
        if (spendLimitMicros is { } limit)
            await RecordAsync(db, ledger.WorkspaceId, period, UsageAlertKind.SpendLimit,
                before.OnDemandBilledMicros, ledger.OnDemandBilledMicros, limit, now, cancellationToken);
    }

    private static async Task RecordAsync(
        IAccountsDbContext db, string workspaceId, UsagePeriod period, UsageAlertKind kind, long before, long after, long limit,
        DateTime now, CancellationToken cancellationToken)
    {
        // A charge that passes several thresholds records only the highest; it stands for the others (UsageAlert.Covers).
        var passed = UsageAlert.Passed(before, after, limit).DefaultIfEmpty(0).Max();
        if (passed == 0)
            return;
        var sent = await db.UsageAlerts.AnyAsync(a =>
            a.WorkspaceId == workspaceId && a.PeriodStart == period.Start && a.Kind == kind && a.Threshold >= passed,
            cancellationToken);
        if (!sent)
            db.UsageAlerts.Add(UsageAlert.Create(workspaceId, period.Start, period.End, kind, passed, after, limit, now));
    }
}

/// <summary>
/// Sends due usage alerts to each workspace's Owners and Admins whose notification preferences ask for them (by default
/// 80 % and 100 %; <see cref="UsageAlert.Covers"/>). Run by <see cref="UsageAlertWorker"/>.
/// </summary>
/// <returns>How many alerts were sent, dropped or rescheduled.</returns>
public sealed record SendUsageAlertsCommand(int BatchSize = 50) : IRequest<int>;

public sealed class SendUsageAlertsCommandHandler : IRequestHandler<SendUsageAlertsCommand, int>
{
    private readonly IAccountsDbContext _db;
    private readonly IEmailSender _email;
    private readonly AppOptions _app;
    private readonly TimeProvider _time;
    private readonly ILogger<SendUsageAlertsCommandHandler> _logger;

    public SendUsageAlertsCommandHandler(
        IAccountsDbContext db, IEmailSender email, IOptions<AppOptions> app, TimeProvider time,
        ILogger<SendUsageAlertsCommandHandler> logger)
    {
        _db = db;
        _email = email;
        _app = app.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<int> Handle(SendUsageAlertsCommand request, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var due = await _db.UsageAlerts
            .Where(a => a.SentAt == null && a.DroppedAt == null && a.NextAttemptAt <= now)
            .OrderBy(a => a.NextAttemptAt).ThenBy(a => a.Id)
            .Take(request.BatchSize)
            .ToListAsync(cancellationToken);

        foreach (var alert in due)
        {
            await SendAsync(alert, now, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
        }
        return due.Count;
    }

    private async Task SendAsync(UsageAlert alert, DateTime now, CancellationToken cancellationToken)
    {
        if (now - alert.CreatedAt > UsageAlert.SendWindow || now >= alert.PeriodEnd)
        {
            alert.Drop("stale", now);
            return;
        }

        var workspace = await _db.Workspaces.AsNoTracking().Include(w => w.Members)
            .FirstOrDefaultAsync(w => w.Id == alert.WorkspaceId && w.DeletedAt == null, cancellationToken);
        var managerIds = workspace?.Members.Where(m => m.Role.CanManageMembers()).Select(m => m.AccountId).ToList() ?? [];
        var managers = await _db.Accounts.AsNoTracking()
            .Where(a => managerIds.Contains(a.Id) && a.DeletedAt == null && a.EmailVerified && a.Email != "")
            .Select(a => new { a.Id, a.Email, a.Name })
            .ToListAsync(cancellationToken);
        // The alert stands for every threshold since the one recorded before it this period.
        var previous = await _db.UsageAlerts.AsNoTracking()
            .Where(a => a.WorkspaceId == alert.WorkspaceId && a.PeriodStart == alert.PeriodStart && a.Kind == alert.Kind &&
                        a.Threshold < alert.Threshold)
            .MaxAsync(a => (int?)a.Threshold, cancellationToken) ?? 0;
        var preferences = await _db.NotificationPreferences.AsNoTracking()
            .Where(p => managerIds.Contains(p.AccountId))
            .ToDictionaryAsync(p => p.AccountId, cancellationToken);
        var recipients = managers
            .Where(m => UsageAlert.Covers(
                preferences.TryGetValue(m.Id, out var chosen) ? chosen.UsageAlertsFor(alert.Kind) : UsageAlert.DefaultThresholds,
                previous, alert.Threshold))
            .ToList();
        if (workspace is null || recipients.Count == 0)
        {
            alert.Drop(workspace is null ? "workspace-deleted" : managers.Count == 0 ? "no-recipients" : "not-wanted", now);
            return;
        }

        var page = alert.Kind == UsageAlertKind.SpendLimit ? "billing" : "usage";
        var url = _app.BuildUrl($"/w/{Uri.EscapeDataString(workspace.Id)}/{page}");
        // Each recipient on their own: one bad address doesn't hold up the others, and a retry (when nobody got it)
        // doesn't send it twice to anyone.
        var sent = 0;
        Exception? failure = null;
        foreach (var recipient in recipients)
        {
            try
            {
                await _email.SendUsageAlertAsync(new UsageAlertEmail(
                    recipient.Email, workspace.IsPersonal ? null : workspace.Name, alert.Kind, alert.Threshold,
                    Money.FormatUsd(alert.UsedMicros), Money.FormatUsd(alert.LimitMicros), alert.PeriodEnd, url,
                    _app.BuildUrl("/email")), cancellationToken);
                sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failure = ex;
            }
        }

        if (sent > 0)
        {
            alert.MarkSent(sent, now);
            _logger.LogInformation("Sent the {Threshold}% {Kind} alert for workspace {WorkspaceId} to {Count} of {Total} people",
                alert.Threshold, alert.Kind, alert.WorkspaceId, sent, recipients.Count);
        }
        else
        {
            alert.Failed(failure!.GetType().Name, now);
            _logger.LogWarning(failure, "Could not send the {Threshold}% {Kind} alert for workspace {WorkspaceId} (attempt {Attempt})",
                alert.Threshold, alert.Kind, alert.WorkspaceId, alert.Attempts);
        }
    }
}

/// <summary>Sends usage alert emails (<see cref="SendUsageAlertsCommand"/>) every minute.</summary>
public sealed class UsageAlertWorker : LeasedWorker
{
    private const int BatchSize = 50;

    public UsageAlertWorker(IServiceScopeFactory scopes, ILogger<UsageAlertWorker> logger)
        : base(scopes, logger)
    {
    }

    protected override string LeaseName => "usage-alerts";

    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);

    protected override async Task<bool> RunOnceAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        await services.GetRequiredService<IMediator>().Send(new SendUsageAlertsCommand(BatchSize), cancellationToken) >= BatchSize;
}
