using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Invitations;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Usage;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Accounts;

/// <summary>Which usage alerts a person gets, in percent: of included usage, and of the on-demand spend limit.</summary>
/// <param name="Thresholds">The thresholds there are to choose from (50, 80, 100), for the form.</param>
public sealed record UsageAlertPreferencesDto(
    IReadOnlyList<int> IncludedUsage, IReadOnlyList<int> SpendLimit, IReadOnlyList<int>? Thresholds = null);

/// <summary>What the person wants to be emailed about, for every app (saas-design.md 12.17).</summary>
/// <param name="Activity">Messages from the apps about something that concerns the person.</param>
/// <param name="Digest">How often they get a summary of what's new in each app: off, weekly or daily.</param>
public sealed record NotificationPreferencesDto(bool Activity, DigestFrequency Digest, UsageAlertPreferencesDto UsageAlerts)
{
    public static NotificationPreferencesDto From(NotificationPreferences preferences) => new(
        preferences.Activity, preferences.Digest, new UsageAlertPreferencesDto(
            preferences.IncludedUsageAlerts, preferences.SpendLimitAlerts, UsageAlert.Thresholds));
}

internal static class NotificationPreferencesQueries
{
    /// <summary>The person's preferences to change, tracked; the defaults, added, when they have none yet.</summary>
    public static async Task<NotificationPreferences> PreferencesForUpdateAsync(
        this IAccountsDbContext db, string accountId, CancellationToken cancellationToken)
    {
        var preferences = await db.NotificationPreferences.FirstOrDefaultAsync(p => p.AccountId == accountId, cancellationToken);
        if (preferences is null)
        {
            preferences = NotificationPreferences.Defaults(accountId, InvitationTokens.Create().Token);
            db.NotificationPreferences.Add(preferences);
        }
        return preferences;
    }
}

/// <summary>The signed-in person's notification preferences, or the defaults when they never changed them.</summary>
public sealed record GetNotificationPreferencesQuery(string AccountId) : IRequest<NotificationPreferencesDto>;

/// <summary>
/// Sets what the signed-in person is emailed about: messages and summaries from the apps, and the usage alerts they get
/// as an Owner or Admin of any workspace (each list is a subset of 50, 80 and 100, empty for none). Membership and
/// security emails can't be turned off.
/// </summary>
public sealed record UpdateNotificationPreferencesCommand(
    string AccountId, bool? Activity, DigestFrequency? Digest, IReadOnlyList<int>? IncludedUsage, IReadOnlyList<int>? SpendLimit)
    : IRequest<NotificationPreferencesDto>;

public sealed class UpdateNotificationPreferencesCommandValidator : AbstractValidator<UpdateNotificationPreferencesCommand>
{
    public UpdateNotificationPreferencesCommandValidator()
    {
        RuleFor(c => c.Activity).NotNull();
        RuleFor(c => c.Digest).NotNull().IsInEnum();
        RuleFor(c => c.IncludedUsage).NotNull().Must(l => l is null || l.Count <= 10).WithMessage("At most 10 thresholds.");
        RuleFor(c => c.SpendLimit).NotNull().Must(l => l is null || l.Count <= 10).WithMessage("At most 10 thresholds.");
    }
}

public sealed class NotificationPreferencesHandlers :
    IRequestHandler<GetNotificationPreferencesQuery, NotificationPreferencesDto>,
    IRequestHandler<UpdateNotificationPreferencesCommand, NotificationPreferencesDto>
{
    private readonly IAccountsDbContext _db;
    private readonly TimeProvider _time;

    public NotificationPreferencesHandlers(IAccountsDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task<NotificationPreferencesDto> Handle(GetNotificationPreferencesQuery request, CancellationToken cancellationToken)
    {
        var preferences = await _db.NotificationPreferences.AsNoTracking()
            .FirstOrDefaultAsync(p => p.AccountId == request.AccountId, cancellationToken);
        return NotificationPreferencesDto.From(preferences ?? NotificationPreferences.Defaults(request.AccountId));
    }

    public Task<NotificationPreferencesDto> Handle(UpdateNotificationPreferencesCommand request, CancellationToken cancellationToken) =>
        _db.RetryOnConflictAsync(async _ =>
        {
            if (!await _db.Accounts.AnyAsync(a => a.Id == request.AccountId && a.DeletedAt == null, cancellationToken))
                throw DomainException.NotFound("account-not-found", "Account not found.");
            var preferences = await _db.PreferencesForUpdateAsync(request.AccountId, cancellationToken);
            var now = _time.GetUtcNow().UtcDateTime;
            preferences.SetAppEmails(request.Activity!.Value, request.Digest!.Value, now);
            preferences.SetUsageAlerts(request.IncludedUsage!, request.SpendLimit!, now);
            await _db.SaveChangesAsync(cancellationToken);
            return NotificationPreferencesDto.From(preferences);
        }, cancellationToken);
}
