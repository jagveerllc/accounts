using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Entitlements;
using Accounts.Application.Workspaces;
using Accounts.Domain.Common;
using Accounts.Domain.Profiles;
using Accounts.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts;
using Jagveer.Platform.Runtime.Database;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Profiles;

/// <summary>A profile as the people who edit it see it: a person their own, a Team's Owners and Admins the Team's and its agents'.</summary>
/// <param name="Handle">Null until there is one. Nothing is public before.</param>
/// <param name="OldHandles">They lead here.</param>
/// <param name="HandleFixedUntil">The handle can't change before, or null when it can now.</param>
/// <param name="Picture">A JPEG.</param>
/// <param name="Hidden">A moderator hid the profile.</param>
public sealed record ProfileDto(
    string Id, ProfileKind Kind, string? TeamId, string? Handle, IReadOnlyList<string> OldHandles, DateTime? HandleFixedUntil, string? Name, string? Bio,
    IReadOnlyList<string> Links, byte[]? Picture, bool Hidden, int Followers, int Following, int Blocked);

/// <summary>Someone in a list of followers, of followed or of blocked profiles.</summary>
public sealed record ProfileLinkDto(string Id, ProfileKind Kind, string? Handle, string? Name, DateTime Since);


public enum ProfileList
{
    Followers,
    Following,
    Blocked
}

public sealed record GetProfileQuery(string AccountId, string ProfileId) : IRequest<ProfileDto>;

/// <summary>Changes everything but the handle and the picture. A Team's and an agent's name is changed where it is used, not here.</summary>
public sealed record EditProfileCommand(string AccountId, string ProfileId, string? Name, string? Bio, IReadOnlyList<string>? Links)
    : IRequest<ProfileDto>;

/// <summary>
/// Picks or changes the handle, which is the address of the workspace in every app too. The one before leads to the new one
/// for good.
/// </summary>
public sealed record ChangeHandleCommand(string AccountId, string Sub, string ProfileId, string Handle) : IRequest<ProfileDto>;

/// <summary>Shows this picture (a JPEG, <see cref="ProfilePicture"/>), or none.</summary>
public sealed record SetPictureCommand(string AccountId, string ProfileId, byte[]? Data) : IRequest<ProfileDto>;

/// <summary>Who follows a profile, whom it follows or whom it blocks, newest first.</summary>
public sealed record ListProfileLinksQuery(string AccountId, string ProfileId, ProfileList List, string? Cursor, int? Limit)
    : IRequest<ListPage<ProfileLinkDto>>;

/// <summary>Ends a follow or a block of the profile. That it isn't there is fine.</summary>
public sealed record EndRelationCommand(string AccountId, string ProfileId, string TargetId, RelationKind Kind) : IRequest;

/// <summary>Whether a handle can be had, for the form. <paramref name="ProfileId"/> is the profile it is for, or null for a new Team.</summary>
public sealed record CheckHandleQuery(string AccountId, string Sub, string Handle, string? ProfileId) : IRequest<HandleCheckDto>;

/// <param name="Reason">Why not, as a sentence.</param>
public sealed record HandleCheckDto(bool Available, string? Reason);

public sealed class ProfileHandlers(IAccountsDbContext db, Handles handles, TimeProvider time) :
    IRequestHandler<GetProfileQuery, ProfileDto>,
    IRequestHandler<EditProfileCommand, ProfileDto>,
    IRequestHandler<ChangeHandleCommand, ProfileDto>,
    IRequestHandler<SetPictureCommand, ProfileDto>,
    IRequestHandler<ListProfileLinksQuery, ListPage<ProfileLinkDto>>,
    IRequestHandler<EndRelationCommand>,
    IRequestHandler<CheckHandleQuery, HandleCheckDto>
{
    private static readonly ListOrder<ProfileRelation> NewestFrom =
        ListOrder<ProfileRelation>.ByDescending(r => r.CreatedAt).ThenByDescending(r => r.SourceId);
    private static readonly ListOrder<ProfileRelation> NewestTo =
        ListOrder<ProfileRelation>.ByDescending(r => r.CreatedAt).ThenByDescending(r => r.TargetId);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task<ProfileDto> Handle(GetProfileQuery request, CancellationToken cancellationToken)
    {
        var (profile, _, _) = await EditableAsync(request.ProfileId, request.AccountId, cancellationToken);
        return await db.DescribeAsync(profile.Id, Now, cancellationToken);
    }

    public async Task<ProfileDto> Handle(EditProfileCommand request, CancellationToken cancellationToken)
    {
        var (profile, workspace, agent) = await EditableAsync(request.ProfileId, request.AccountId, cancellationToken);
        await db.RequireVisibleAsync(workspace.Id, profile.Id, cancellationToken);
        profile.Describe(workspace.IsPersonal && agent is null ? request.Name : null, request.Bio, request.Links);
        await db.SaveChangesAsync(cancellationToken);
        return await db.DescribeAsync(profile.Id, Now, cancellationToken);
    }

    public async Task<ProfileDto> Handle(ChangeHandleCommand request, CancellationToken cancellationToken)
    {
        var id = await db.RetryOnConflictAsync(async _ =>
        {
            // First whether they may, so that nobody else learns anything from the answer.
            var (profile, workspace, agent) = await EditableAsync(request.ProfileId, request.AccountId, cancellationToken);
            await db.RequireVisibleAsync(workspace.Id, profile.Id, cancellationToken);
            var card = await db.CardAsync(profile.Id, cancellationToken);
            if (card.Handle == request.Handle)
                return profile.Id;
            await handles.TakeAsync(profile.Id, request.Handle, request.Sub, cancellationToken);
            if (agent is null)
                workspace.ChangeSlug(request.AccountId, request.Handle, Now);
            else
                workspace.ChangeAgentHandle(agent, request.Handle, Now);
            await db.SaveChangesAsync(cancellationToken);
            return profile.Id;
        }, cancellationToken);
        return await db.DescribeAsync(id, Now, cancellationToken);
    }

    public async Task<ProfileDto> Handle(SetPictureCommand request, CancellationToken cancellationToken)
    {
        var id = await db.InTransactionAsync(async ct =>
        {
            db.ClearChanges();
            var (profile, _, _) = await EditableAsync(request.ProfileId, request.AccountId, ct);
            var picture = request.Data is null ? null : ProfilePicture.Create(profile.Id, request.Data, Now);
            await db.LockProfilesAsync(ct);
            await db.RequireVisibleAsync(profile.WorkspaceId, profile.Id, ct);
            await db.ProfilePictures.Where(p => p.ProfileId == profile.Id).ExecuteDeleteAsync(ct);
            if (picture is not null)
                db.ProfilePictures.Add(picture);
            profile.Show(picture);
            await db.SaveChangesAsync(ct);
            return profile.Id;
        }, cancellationToken);
        return await db.DescribeAsync(id, Now, cancellationToken);
    }

    public async Task<ListPage<ProfileLinkDto>> Handle(ListProfileLinksQuery request, CancellationToken cancellationToken)
    {
        var (profile, _, _) = await EditableAsync(request.ProfileId, request.AccountId, cancellationToken);
        var kind = request.List == ProfileList.Blocked ? RelationKind.Block : RelationKind.Follow;
        var relations = db.ProfileRelations.AsNoTracking().Where(r => r.Kind == kind);
        var followers = request.List == ProfileList.Followers;
        var page = followers
            ? await NewestFrom.PageAsync(relations.Where(r => r.TargetId == profile.Id), request.Cursor, request.Limit, cancellationToken)
            : await NewestTo.PageAsync(relations.Where(r => r.SourceId == profile.Id), request.Cursor, request.Limit, cancellationToken);
        var links = page.Items.Select(r => (Id: followers ? r.SourceId : r.TargetId, r.CreatedAt)).ToList();
        var cards = await db.CardsAsync(links.Select(l => l.Id).ToList(), cancellationToken);
        return page.With<ProfileLinkDto>(links.Where(l => cards.ContainsKey(l.Id)).Select(l => (Card: cards[l.Id], l.CreatedAt))
            .Select(l => new ProfileLinkDto(l.Card.Id, l.Card.Kind, l.Card.Handle, l.Card.Name, l.CreatedAt)).ToList());
    }

    public async Task Handle(EndRelationCommand request, CancellationToken cancellationToken)
    {
        var (profile, _, _) = await EditableAsync(request.ProfileId, request.AccountId, cancellationToken);
        await db.RetryOnConflictAsync(async _ =>
        {
            if (await db.ProfileRelations.FirstOrDefaultAsync(
                    r => r.SourceId == profile.Id && r.TargetId == request.TargetId && r.Kind == request.Kind, cancellationToken) is not { } relation)
                return false;
            db.ProfileRelations.Remove(relation);
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
    }

    public async Task<HandleCheckDto> Handle(CheckHandleQuery request, CancellationToken cancellationToken)
    {
        if (request.ProfileId is { } id)
            await EditableAsync(id, request.AccountId, cancellationToken);
        var refusal = await handles.RefusalAsync(request.Handle, request.ProfileId, request.Sub, cancellationToken);
        return new HandleCheckDto(refusal is null, refusal?.Message);
    }

    /// <summary>
    /// The profile with its workspace (and the agent, for one of those), for an Owner or Admin. To people outside the workspace
    /// it isn't there, and nobody edits a removed agent's.
    /// </summary>
    private async Task<(Profile Profile, Workspace Workspace, WorkspaceAgent? Agent)> EditableAsync(
        string profileId, string accountId, CancellationToken cancellationToken)
    {
        var profile = await db.Profiles.FirstOrDefaultAsync(p => p.Id == profileId, cancellationToken) ?? throw ProfileCards.NotFound();
        var workspace = await db.FindActiveAsync(profile.WorkspaceId, cancellationToken);
        if (workspace?.FindMember(accountId) is null)
            throw ProfileCards.NotFound();
        workspace.RequireManager(accountId);
        var agent = workspace.Agents.FirstOrDefault(a => a.Id == profile.Id);
        return agent is not null || profile.Id == workspace.Id ? (profile, workspace, agent) : throw ProfileCards.NotFound();
    }
}

internal static class ProfileViews
{
    public static async Task<ProfileDto> DescribeAsync(this IAccountsDbContext db, string id, DateTime now, CancellationToken cancellationToken)
    {
        db.ClearChanges();
        var card = await db.CardAsync(id, cancellationToken);
        var own = await db.Handles.AsNoTracking().Where(h => h.ProfileId == id).ToListAsync(cancellationToken);
        var picture = card.Picture is null
            ? null
            : await db.ProfilePictures.Where(p => p.Id == card.Picture).Select(p => p.Data).SingleOrDefaultAsync(cancellationToken);
        Task<int> CountAsync(IQueryable<ProfileRelation> relations, RelationKind kind) => relations.CountAsync(r => r.Kind == kind, cancellationToken);
        var outgoing = db.ProfileRelations.Where(r => r.SourceId == id);
        return new ProfileDto(
            card.Id, card.Kind, card.TeamId, card.Handle, card.OldHandles, Handles.NextChange(own, now), card.Name, card.Bio, card.Links, picture, card.Hidden,
            await CountAsync(db.ProfileRelations.Where(r => r.TargetId == id), RelationKind.Follow),
            await CountAsync(outgoing, RelationKind.Follow), await CountAsync(outgoing, RelationKind.Block));
    }
}
