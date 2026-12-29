using System.Globalization;
using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Moderation;
using Accounts.Application.Profiles;
using Accounts.Domain.Common;
using Accounts.Domain.Entitlements;
using Accounts.Domain.Moderation;
using Accounts.Domain.Profiles;
using Accounts.Domain.Workspaces;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Administration;

/// <summary>Exact profile lookup only. Staff may remove fields but never choose replacement identity data.</summary>
public sealed class IdentityResource(IAccountsDbContext db, IOptions<AdministrationOptions> options, TimeProvider time,
    ISender sender, ReservedHandles reserved, Handles handles, IOptions<ProfileSupportOptions> support)
    : ReviewedResource(db, options, time, support.Value.LegacyDisabled ? MigratedDefinition : Definition)
{
    public static AdminResource Definition { get; } = Define("profiles", AdminGroups.People, "Profile actions",
        "Search by exact workspace or agent ID. For a retired name search release- followed by its reclaim request ID. A second authorized reviewer must approve within 24 hours.",
        [new("records", "Profiles")],
        new("hide", "Request suspension", "Hide the profile everywhere. The owner receives the reason.", Kind: "remove"),
        new("restore", "Request release", "Lift the Accounts suspension. Independent restrictions remain in effect."),
        new("clear", "Remove a field", "Clear just one selected field. No replacement text is accepted.",
            Fields: [new("field", "Field (name, bio, picture or links)", "text", true, 7)], Kind: "remove"),
        new("reclaim", "Reclaim handle", "Retire the selected current or previous handle.",
            Fields: [new("index", "Handle number (0 is current)", "text", true, 4)], Kind: "remove"),
        new("release", "Request release of an unused name", "Only eligible unpublished personal names can be released. Check external references and impersonation risk first."),
        new("reserve", "Reserved handle exception", "Allow this profile alone to select an eligible reserved brand handle for 24 hours.",
            Fields: [new("handle", "Exact reserved brand handle", "text", true, 40)]));

    public static AdminResource MigratedDefinition { get; } = Definition with
    {
        Actions = Definition.Actions.Where(action => action.Id is not ("hide" or "restore")).ToArray()
    };

    private static readonly Dictionary<string, ProfilePart> Parts = new()
    {
        ["bio"] = ProfilePart.Bio, ["picture"] = ProfilePart.Picture, ["links"] = ProfilePart.Links, ["name"] = ProfilePart.Name
    };

    private static string? Handle(ProfileCard card, string? index)
    {
        if (!int.TryParse(index, NumberStyles.None, CultureInfo.InvariantCulture, out var i) || i > 30) return null;
        return i == 0 ? card.Handle : card.OldHandles.ElementAtOrDefault(i - 1);
    }

    private async Task<AdminItem> DescribeAsync(ProfileCard card, CancellationToken ct)
    {
        var local = await Database.ReportCases.AsNoTracking()
            .Where(c => c.ItemId == card.Id && c.Kind == ReportCase.ProfileKind)
            .Select(c => new { c.Revision, c.Hidden, c.State }).SingleOrDefaultAsync(ct);
        var holds = await Database.ProfileRestrictions.AsNoTracking().Where(r => r.ProfileId == card.Id)
            .OrderBy(r => r.Source).Select(r => new { r.Source, r.Position, r.Hidden }).ToArrayAsync(ct);
        var staff = await Database.Members.Where(m => m.WorkspaceId == (card.TeamId ?? card.Id))
            .OrderBy(m => m.AccountId).Select(m => new { m.AccountId, m.Role }).ToArrayAsync(ct);
        var revision = CatalogProposal.Digest(new { card, local, holds, staff });
        var actions = new List<string>();
        if (!support.Value.LegacyDisabled && card.Kind != ProfileKind.Agent)
        {
            if (local?.Hidden == true) actions.Add("restore");
            else actions.Add("hide");
            if (local?.State is CaseState.Open or CaseState.Appealed)
                actions.Add(local.Hidden ? "hide" : "restore");
        }
        if (card.Handle != null || card.OldHandles.Count > 0) actions.Add("reclaim");
        if (card.Picture != null || card.Bio != null || card.Links.Count > 0 ||
            card.Kind == ProfileKind.Person && card.Name != null) actions.Add("clear");
        if (!card.Hidden) actions.Add("reserve");
        var history = string.Join(", ", card.OldHandles.Take(30).Select((name, i) => $"{i + 1} @{name}"));
        var details = $"Name {card.Name ?? "—"} · Bio {card.Bio ?? "—"} · Picture {(card.Picture == null ? "absent" : "present")} · " +
            $"Links {card.Links.Count} · Handle 0 {card.Handle ?? "—"} · {history}";
        if (details.Length > 1800) details = details[..1799] + "…";
        var state = local?.Hidden == true ? "Accounts hold" : card.Hidden ? "Independent hold" : "Visible";
        if (local?.Hidden == true && holds.Any(h => h.Hidden)) state += " and independent hold";
        return Row(card.Id, revision, card.Kind.ToString(), card.Id, state, details, actions.ToArray()) with { ScopeId = card.TeamId ?? card.Id };
    }

    // A deleted or untraceable profile cannot establish nonpublication, even after reader records expire.
    // A release is a separate decision from the reclamation and cannot apply to a reserved or hashed name.
    private async Task<AdminItem?> ReleaseAsync(string query, CancellationToken ct)
    {
        if (!query.StartsWith("release-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(query[8..], "N", out var id) || query != $"release-{id:N}") return null;
        var record = await Database.StaffDecisions.AsNoTracking().SingleOrDefaultAsync(d =>
            d.Resource == "profiles" && d.Action == "reclaim" && d.Stage == "approved" && d.Previous == id, ct);
        if (record == null || record.RecordedAt.Add(TakenHandle.ChangeInterval) > Now) return null;
        var profile = record.Target;
        var name = await Database.Handles.AsNoTracking().Where(h => h.ReclaimedBy == id && h.ProfileId == null)
            .Select(h => h.Name).SingleOrDefaultAsync(ct);
        if (name == null || !Slugs.IsValid(name) || reserved.Contains(name) ||
            !await Database.Workspaces.AnyAsync(w => w.Id == profile && w.Kind == WorkspaceKind.Personal &&
                w.DeletedAt == null && w.Members.Count == 1, ct) ||
            await Database.Workspaces.AnyAsync(w => w.Slug == name, ct) ||
            await Database.Agents.AnyAsync(a => a.Handle == name, ct) ||
            await Database.ProfileReaders.AnyAsync(r => r.ProfileId == profile, ct) ||
            await Database.ProfileRelations.AnyAsync(r => r.SourceId == profile || r.TargetId == profile, ct) ||
            await Database.ProfileRestrictions.AnyAsync(r => r.ProfileId == profile, ct) ||
            await Database.ReportCases.AnyAsync(c => c.AuthorWorkspaceId == profile, ct)) return null;
        var owner = await Database.Members.Where(m => m.WorkspaceId == profile).Select(m => m.AccountId).SingleAsync(ct);
        var revision = CatalogProposal.Digest(new { profile, owner, record.Id, name });
        return Row(query, revision, "Retired name", profile, "Eligible for review",
            $"@{name} was retired on {record.RecordedAt:O}. Confirm no external use or risk of impersonation.", ["release"])
            with { ScopeId = profile };
    }

    protected override async Task<List<AdminItem>> TargetsAsync(string query, CancellationToken ct)
    {
        if (query.StartsWith("release-", StringComparison.Ordinal))
            return await ReleaseAsync(query, ct) is { } released ? [released] : [];
        if (!Ids.IsValid(query, Ids.Workspace) && !Ids.IsValid(query, Ids.Agent)) return [];
        var cards = await Database.CardsAsync([query], ct);
        if (!cards.TryGetValue(query, out var card)) return [];
        return [await DescribeAsync(card, ct)];
    }

    protected override Task<bool> IndependentAsync(string? scopeId, string actor, CancellationToken ct) =>
        Database.Workspaces.AnyAsync(w => w.Id == scopeId && w.DeletedAt == null && !w.Members.Any(m => m.AccountId == actor), ct);

    protected override async Task<AdminItem> VerifyAsync(string target, string action, string? value,
        string[] staffIds, CancellationToken ct)
    {
        if (action == "release")
        {
            var release = await ReleaseAsync(target, ct) ?? throw Stale();
            foreach (var actor in staffIds)
                if (!await IndependentAsync(release.ScopeId, actor, ct)) throw Denied();
            return release;
        }
        var card = await Database.CardAsync(target, ct);
        var workspace = card.TeamId ?? card.Id;
        if (await Database.Members.AnyAsync(m => m.WorkspaceId == workspace && staffIds.Contains(m.AccountId), ct))
            throw Denied();
        if (action == "reclaim" && Handle(card, value) == null) throw Invalid();
        if (action == "clear" && value switch
            {
                "name" => card.Kind != ProfileKind.Person || card.Name == null,
                "bio" => card.Bio == null,
                "links" => card.Links.Count == 0,
                "picture" => card.Picture == null,
                _ => true
            }) throw Invalid();
        if (action == "reserve" && (!Slugs.IsValid(value) || Slugs.IsReserved(value!) ||
            !reserved.Contains(value!) || await handles.IsTakenAsync(value!, null, ct))) throw Invalid();
        return await DescribeAsync(card, ct);
    }

    protected override async Task ApplyAsync(StaffDecision request, string approver, CancellationToken ct)
    {
        if (request.Action == "release")
        {
            var id = Guid.ParseExact(request.Target[8..], "N");
            var name = await Database.Handles.SingleAsync(h => h.ReclaimedBy == id && h.ProfileId == null, ct);
            Database.Handles.Remove(name);
            await Database.SaveChangesAsync(ct);
            return;
        }
        var subject = await Database.Accounts.Where(a => a.Id == approver && a.DeletedAt == null).Select(a => a.Sub).SingleAsync(ct);
        if (request.Action is "hide" or "restore")
        {
            await sender.Send(new DecideProfileCommand(subject, approver, request.Target, request.Action == "hide", request.Reason)
                { ReviewId = request.Id }, ct);
            return;
        }
        if (request.Action == "reserve") return; // Handles checks the bound, time-limited approval at use.
        var card = await Database.CardAsync(request.Target, ct);
        await sender.Send(new ClearProfileCommand(subject, approver, request.Target,
            request.Action == "clear" ? [Parts[request.Value!]] : [],
            request.Action == "reclaim" ? [Handle(card, request.Value) ?? throw Stale()] : [], request.Reason)
            { ReviewId = request.Id }, ct);
    }
}
