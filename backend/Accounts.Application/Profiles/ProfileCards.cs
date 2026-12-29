using System.Text.Json.Serialization;
using Accounts.Application.Abstractions;
using Accounts.Domain.Common;
using Accounts.Domain.Moderation;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Profiles;

public enum ProfileKind
{
    Person,
    Team,
    Agent
}

/// <summary>A profile as the apps keep it (saas-design.md 12.19).</summary>
/// <param name="Sub">Of a person.</param>
/// <param name="TeamId">Of an agent.</param>
/// <param name="Handle">Null until there is one, and then nothing here is public.</param>
/// <param name="OldHandles">They lead here.</param>
/// <param name="Name">The one a person chose to show, the Team's or the agent's. Null: the handle is the name.</param>
/// <param name="Picture">The ID for <c>GET /v1/pictures/{id}</c>, new with every picture, or null.</param>
/// <param name="Hidden">A moderator hid it.</param>
public sealed record ProfileCard(
    string Id, ProfileKind Kind, string? Sub, string? TeamId, string? Handle, IReadOnlyList<string> OldHandles, string? Name, string? Bio,
    IReadOnlyList<string> Links, string? Picture, bool Hidden)
{
    /// <summary>How an email or a list names it.</summary>
    [JsonIgnore]
    public string DisplayName => Handle is null ? Name ?? "Someone" : Name is null ? "@" + Handle : $"{Name} (@{Handle})";
}

public static class ProfileCards
{
    public static DomainException NotFound() => DomainException.NotFound("profile-not-found", "There is no such profile.");

    public static async Task RequireVisibleAsync(this IAccountsDbContext db, string workspaceId, string profileId, CancellationToken ct)
    {
        if (await db.ProfileRestrictions.AnyAsync(r => r.Hidden &&
                (r.ProfileId == workspaceId || r.ProfileId == profileId), ct) ||
            await db.ReportCases.AnyAsync(c => c.Hidden && c.AuthorWorkspaceId == workspaceId &&
            (c.Kind == ReportCase.ProfileKind && c.ItemId == workspaceId ||
             c.Kind == ReportCase.AgentKind && c.ItemId == profileId), ct))
            throw DomainException.Forbidden("profile-hidden", "A moderator hid this profile. You can appeal the decision.");
    }

    /// <summary>The cards of these profiles, without the ones that are deleted or never were.</summary>
    public static async Task<Dictionary<string, ProfileCard>> CardsAsync(
        this IAccountsDbContext db, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
            return [];
        var profiles = await db.Profiles.AsNoTracking().Where(p => ids.Contains(p.Id))
            .Join(db.Workspaces.Where(w => w.DeletedAt == null), p => p.WorkspaceId, w => w.Id, (p, w) => new
            {
                Profile = p, w.Kind, w.Name, w.Slug,
                Agent = db.Agents.Where(a => a.Id == p.Id).Select(a => new { a.Name, a.Handle }).FirstOrDefault(),
                Sub = w.Kind != WorkspaceKind.Personal || w.Id != p.Id
                    ? null
                    : w.Members.Join(db.Accounts, m => m.AccountId, a => a.Id, (_, a) => a.Sub).FirstOrDefault(),
                Hidden = db.ProfileRestrictions.Any(r => r.ProfileId == p.Id && r.Hidden) ||
                         db.ReportCases.Any(c => c.AuthorWorkspaceId == p.WorkspaceId && c.ItemId == p.Id && c.Hidden &&
                                                 (c.Kind == ReportCase.ProfileKind || c.Kind == ReportCase.AgentKind))
            }).ToListAsync(cancellationToken);
        var handles = (await db.Handles.AsNoTracking().Where(h => h.ProfileId != null && ids.Contains(h.ProfileId))
            .OrderByDescending(h => h.TakenAt).ThenBy(h => h.Name).ToListAsync(cancellationToken)).ToLookup(h => h.ProfileId!, h => h.Name);
        return profiles.Select(p =>
        {
            var kind = p.Profile.Id != p.Profile.WorkspaceId ? ProfileKind.Agent
                : p.Kind == WorkspaceKind.Personal ? ProfileKind.Person : ProfileKind.Team;
            var taken = handles[p.Profile.Id].ToList();
            // A removed agent has only its handles, and the newest is the one it had.
            var address = kind != ProfileKind.Agent ? p.Slug : p.Agent is null ? taken.FirstOrDefault() : p.Agent.Handle;
            return new ProfileCard(
                p.Profile.Id, kind, p.Sub, kind == ProfileKind.Agent ? p.Profile.WorkspaceId : null,
                taken.Find(h => h == address), taken.Where(h => h != address).ToList(),
                kind switch { ProfileKind.Person => p.Profile.Name, ProfileKind.Team => p.Name, _ => p.Agent?.Name ?? p.Profile.Name },
                p.Profile.Bio, p.Profile.Links, p.Profile.PictureId, p.Hidden);
        }).ToDictionary(c => c.Id, StringComparer.Ordinal);
    }

    public static async Task<ProfileCard> CardAsync(this IAccountsDbContext db, string id, CancellationToken cancellationToken) =>
        (await db.CardsAsync([id], cancellationToken)).GetValueOrDefault(id) ?? throw NotFound();
}
