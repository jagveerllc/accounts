using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Common;
using Accounts.Domain.Common;
using Accounts.Domain.Entitlements;
using Accounts.Domain.Invitations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Administration;

/// <summary>Only the signed-in owner of the verified address can make an opt-in eligible for review.</summary>
public sealed class InvitationConsent(IAccountsDbContext db, PrivacyHashes hashes, TimeProvider clock)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<InvitedAddress?> AddressAsync(string accountId, CancellationToken ct)
    {
        var email = await db.Accounts.AsNoTracking().Where(a => a.Id == accountId && a.DeletedAt == null && a.EmailVerified)
            .Select(a => a.Email).SingleOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(email)) return null;
        var candidates = hashes.Invitation(email);
        var records = await db.InvitedAddresses.Where(a => candidates.Contains(a.AddressHash) && a.BlockedAt != null)
            .ToListAsync(ct);
        return records.Count == 1 ? records[0] : null;
    }

    public async Task<string?> StateAsync(string accountId, CancellationToken ct)
    {
        var address = await AddressAsync(accountId, ct);
        if (address == null) return null;
        var since = Now.AddHours(-24);
        return address.Reinstatement is { } id && await db.StaffDecisions.AnyAsync(d => d.Id == id &&
            d.ActorId == accountId && d.Resource == "invitation-consent" && d.RecordedAt > since, ct) ? "requested" : "blocked";
    }

    public Task<string> SetAsync(string accountId, bool request, CancellationToken ct) =>
        db.RetryTransactionAsync(async (_, token) =>
        {
            await db.LockLiveAccountAsync(accountId, token);
            var address = await AddressAsync(accountId, token) ??
                throw DomainException.Conflict("stale-revision", "There is no eligible invitation preference.");
            Guid? consent = null;
            if (request)
            {
                if (await StateAsync(accountId, token) == "requested") return "requested";
                var id = Guid.NewGuid();
                consent = id;
                db.StaffDecisions.Add(new StaffDecision
                {
                    Id = id, Resource = "invitation-consent", Target = accountId, ActorId = accountId,
                    Action = "reinstate", Stage = "consent", Reason = "Verified owner requested invitation emails",
                    Revision = id.ToString("N"), RecordedAt = Now, Fingerprint = CatalogProposal.Digest(new { id, accountId })
                });
            }
            else if (address.Reinstatement is { } original && await db.StaffDecisions.AnyAsync(d =>
                d.Id == original && d.Resource == "invitation-consent" && d.ActorId == accountId, token))
            {
                db.StaffDecisions.Add(new StaffDecision
                {
                    Id = Guid.NewGuid(), Previous = original, Resource = "invitation-consent", Target = accountId,
                    ActorId = accountId, Action = "reinstate", Stage = "withdrawn", Reason = "Verified owner withdrew request",
                    Revision = original.ToString("N"), RecordedAt = Now, Fingerprint = CatalogProposal.Digest(new { original, accountId })
                });
            }
            address.RequestReinstatement(consent);
            await db.SaveChangesAsync(token);
            return request ? "requested" : "blocked";
        }, ct);
}

public sealed class InvitationResource(IAccountsDbContext db, IOptions<AdministrationOptions> options,
    TimeProvider time, InvitationConsent consent) : ReviewedResource(db, options, time, Definition)
{
    public static AdminResource Definition { get; } = Define("invitations", AdminGroups.People, "Invitations by email",
        "People who had stopped invitations to their address and want them again. They asked while signed in, with a verified address. A request ends after 24 hours.",
        Plain, [new("records", "To review", Queue: true)],
        new AdminAction("reinstate", "Allow invitations again", "People can invite this address again.", RequiresReason: false, Kind: "approve"));

    protected override async Task<List<AdminItem>> TargetsAsync(string query, CancellationToken ct)
    {
        var since = Now.AddHours(-24);
        var active = await (from address in Database.InvitedAddresses.AsNoTracking()
                            join decision in Database.StaffDecisions on address.Reinstatement equals decision.Id
                            where address.BlockedAt != null && decision.Resource == "invitation-consent" &&
                                  decision.RecordedAt > since && (query == "" || decision.Target == query)
                            orderby decision.RecordedAt, decision.Id
                            select decision).Take(100).ToListAsync(ct);
        var rows = new List<AdminItem>();
        foreach (var d in active)
        {
            if ((await consent.AddressAsync(d.Target, ct))?.Reinstatement != d.Id) continue;
            rows.Add(Row(d.Target, d.Revision, "Verified opt-in", d.Target, "Blocked",
                $"Owner requested future invitations at {d.RecordedAt:O}. Other email preferences stay unchanged.", ["reinstate"]) with { ScopeId = d.Target });
        }
        return rows;
    }

    protected override Task<bool> IndependentAsync(string? scopeId, string actor, CancellationToken ct) =>
        Task.FromResult(scopeId != null && scopeId != actor);

    protected override async Task<AdminItem> VerifyAsync(string target, string action, string? value, string[] staffIds, CancellationToken ct)
    {
        if (!Ids.IsValid(target, Ids.Account) || staffIds.Contains(target)) throw Denied();
        await Database.LockLiveAccountAsync(target, ct);
        return (await TargetsAsync(target, ct)).SingleOrDefault() ?? throw Stale();
    }

    protected override async Task ApplyAsync(StaffDecision request, string approver, CancellationToken ct)
    {
        var address = await consent.AddressAsync(request.Target, ct) ?? throw Stale();
        address.Reinstate(Guid.ParseExact(request.Revision, "N"));
        await Database.SaveChangesAsync(ct);
    }
}
