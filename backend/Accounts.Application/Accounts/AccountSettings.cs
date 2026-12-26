using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using FluentValidation;
using Jagveer.Platform.Contracts.Accounts;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Accounts;

/// <summary>
/// What a person decided for themselves (saas-design.md 12.20): the settings that every app shares, and those of
/// <paramref name="Product"/>. Empty for somebody that Accounts doesn't know, whose app shows its defaults.
/// </summary>
/// <param name="Sub">The person's subject, as the apps know them.</param>
/// <param name="Product">The app that asks, or null for the account center, which has the shared ones only.</param>
public sealed record GetAccountSettingsQuery(string Sub, string? Product) : IRequest<IReadOnlyDictionary<string, JsonElement>>;

/// <summary>Keeps one setting, at once for every device. A shared one is the same in every app.</summary>
public sealed record SetAccountSettingCommand(string Sub, string? Product, string Key, JsonElement Value) : IRequest;

public sealed class SetAccountSettingCommandValidator : AbstractValidator<SetAccountSettingCommand>
{
    public SetAccountSettingCommandValidator() => RuleFor(c => c).Custom((command, context) =>
    {
        if (PersonSettings.FindError(command.Key, command.Value) is { } error)
            context.AddFailure(nameof(command.Value), error);
        else if (command.Product is null && !PersonSettings.IsShared(command.Key))
            context.AddFailure(nameof(command.Key), "The account center keeps only the settings that every app shares.");
    });
}

public sealed class AccountSettingsHandlers :
    IRequestHandler<GetAccountSettingsQuery, IReadOnlyDictionary<string, JsonElement>>, IRequestHandler<SetAccountSettingCommand>
{
    private readonly IAccountsDbContext _db;
    private readonly TimeProvider _time;

    public AccountSettingsHandlers(IAccountsDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task<IReadOnlyDictionary<string, JsonElement>> Handle(
        GetAccountSettingsQuery request, CancellationToken cancellationToken)
    {
        var product = request.Product ?? AccountSetting.EveryApp;
        return await _db.AccountSettings.AsNoTracking()
            .Where(s => s.Product == AccountSetting.EveryApp || s.Product == product)
            .Join(_db.Accounts.Where(a => a.Sub == request.Sub && a.DeletedAt == null), s => s.AccountId, a => a.Id, (s, _) => s)
            .OrderBy(s => s.Key)
            .ToDictionaryAsync(s => s.Key, s => JsonElement.Parse(s.Value), cancellationToken);
    }

    public async Task Handle(SetAccountSettingCommand request, CancellationToken cancellationToken)
    {
        var product = PersonSettings.IsShared(request.Key) ? AccountSetting.EveryApp : request.Product!;
        var accountId = await _db.Accounts.AsNoTracking()
            .Where(a => a.Sub == request.Sub && a.DeletedAt == null).Select(a => a.Id).FirstOrDefaultAsync(cancellationToken)
            ?? throw DomainException.NotFound("account-not-found", "Account not found.");
        await _db.InTransactionAsync(async ct =>
        {
            _db.ClearChanges();
            // One change of a person's settings at a time, and none after the account was deleted.
            await _db.LockLiveAccountAsync(accountId, ct);
            var now = _time.GetUtcNow().UtcDateTime;
            var kept = await _db.AccountSettings
                .FirstOrDefaultAsync(s => s.AccountId == accountId && s.Product == product && s.Key == request.Key, ct);
            if (kept is not null)
                kept.Set(request.Value.GetRawText(), now);
            else if (await _db.AccountSettings.CountAsync(s => s.AccountId == accountId && s.Product == product, ct) >= AccountSetting.MaxPerProduct)
                throw AccountSetting.TooMany();
            else
                _db.AccountSettings.Add(AccountSetting.Create(accountId, product, request.Key,
                    request.Value.GetRawText(), now));
            await _db.SaveChangesAsync(ct);
            return true;
        }, cancellationToken);
    }
}
