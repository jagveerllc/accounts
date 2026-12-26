using System.Text.Json.Serialization;
using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Email;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Moderation;
using Accounts.Domain.Profiles;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Profiles;

/// <summary>
/// An app says whom it knows (<c>POST /v1/profiles</c>, saas-design.md 12.19). It gets their cards, and from then on hears what
/// changes about them, and about follows and blocks between those it knows.
/// </summary>
public sealed record KnowProfilesCommand(string Product, IReadOnlyList<string> Ids) : IRequest<IReadOnlyList<ProfileCard>>
{
    public const int MaxIds = 100;
}

/// <summary>
/// What changed about those an app knows, in commit order (<c>GET /v1/profile-changes</c>). An event tells how things are now,
/// and each profile, follow and block is in the list once, at its newest place.
/// </summary>
public sealed record GetProfileChangesQuery(string Product, long After, int Limit) : IRequest<ProfileChangePage>
{
    public const int MaxPageSize = 100;
}

/// <param name="TargetId">Who is followed or blocked.</param>
/// <param name="On">Whether the follow or block is there.</param>
/// <param name="Since">When it was made, if it is there.</param>
/// <param name="Profile">For a <c>profile</c>, or null when it was deleted.</param>
public sealed record ProfileChangeEvent(
    long Id, ProfileChangeKind Kind, string ProfileId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? On,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? Since,
    ProfileCard? Profile);

/// <param name="NextCursor">Can be past the last event, over changes that don't concern the app.</param>
public sealed record ProfileChangePage(IReadOnlyList<ProfileChangeEvent> Events, long NextCursor);

/// <summary>The picture of someone the app knows, by the ID on the card.</summary>
public sealed record GetPictureQuery(string Product, string PictureId) : IRequest<byte[]>;

/// <summary>
/// A person who is signed in to the app, or one of its own agents, follows or blocks someone the app knows, or no longer does.
/// It counts in every app. A block ends follows both ways, and nobody can find out about it. A Team that is blocked or hidden
/// takes its agents along.
/// </summary>
public sealed record SetRelationCommand(string Product, string SourceId, string TargetId, RelationKind Kind, bool On) : IRequest;

public sealed class KnowProfilesCommandValidator : AbstractValidator<KnowProfilesCommand>
{
    public KnowProfilesCommandValidator()
    {
        RuleFor(c => c.Ids).NotNull().Must(ids => ids is null || ids.Count <= KnowProfilesCommand.MaxIds)
            .WithMessage($"At most {KnowProfilesCommand.MaxIds} IDs.");
        RuleForEach(c => c.Ids).NotNull().MaximumLength(Ids.MaxLength);
    }
}

public sealed class GetProfileChangesQueryValidator : AbstractValidator<GetProfileChangesQuery>
{
    public GetProfileChangesQueryValidator()
    {
        RuleFor(q => q.After).GreaterThanOrEqualTo(0);
        RuleFor(q => q.Limit).InclusiveBetween(1, GetProfileChangesQuery.MaxPageSize);
    }
}

public sealed class AppProfileHandlers(IAccountsDbContext db, AppEmailQueue emails, IOptions<AppOptions> app, TimeProvider time) :
    IRequestHandler<KnowProfilesCommand, IReadOnlyList<ProfileCard>>,
    IRequestHandler<GetProfileChangesQuery, ProfileChangePage>,
    IRequestHandler<GetPictureQuery, byte[]>,
    IRequestHandler<SetRelationCommand>
{
    public async Task<IReadOnlyList<ProfileCard>> Handle(KnowProfilesCommand request, CancellationToken cancellationToken)
    {
        var ids = request.Ids.Distinct(StringComparer.Ordinal).ToArray();
        if ((await NewAsync(request.Product, ids, cancellationToken)).Length > 0)
            await db.InTransactionAsync(async ct =>
            {
                db.ClearChanges();
                await db.LockProfilesAsync(ct);
                var added = await NewAsync(request.Product, ids, ct);
                db.ProfileReaders.AddRange(added.Select(id => ProfileReader.Create(request.Product, id)));
                await db.SaveChangesAsync(ct);
                // The app has never heard of these, because it didn't know both ends.
                var known = Known(request.Product);
                var relations = await db.ProfileRelations.AsNoTracking()
                    .Where(r => added.Contains(r.SourceId) && known.Contains(r.TargetId) || added.Contains(r.TargetId) && known.Contains(r.SourceId))
                    .ToListAsync(ct);
                var now = time.GetUtcNow().UtcDateTime;
                db.ProfileChanges.AddRange(relations.Select(r => ProfileChange.Of(r, now)));
                return await db.SaveChangesAsync(ct);
            }, cancellationToken);
        // After the save: whatever changes later is in the list of changes.
        return [.. (await db.CardsAsync(ids, cancellationToken)).Values];
    }

    public async Task<ProfileChangePage> Handle(GetProfileChangesQuery request, CancellationToken cancellationToken)
    {
        // First: a change that commits meanwhile is in the next page.
        var newest = await db.ProfileChanges.MaxAsync(c => (long?)c.Id, cancellationToken) ?? 0;
        var known = Known(request.Product);
        var changes = await db.ProfileChanges.AsNoTracking()
            .Where(c => c.Id > request.After && c.Id <= newest && known.Contains(c.ProfileId) && (c.TargetId == "" || known.Contains(c.TargetId)))
            .OrderBy(c => c.Id).Take(request.Limit).ToListAsync(cancellationToken);
        var cards = await db.CardsAsync(
            changes.Where(c => c.Kind == ProfileChangeKind.Profile).Select(c => c.ProfileId).ToList(), cancellationToken);
        var sources = changes.Where(c => c.Kind != ProfileChangeKind.Profile).Select(c => c.ProfileId).Distinct().ToList();
        var targets = changes.Where(c => c.Kind != ProfileChangeKind.Profile).Select(c => c.TargetId).Distinct().ToList();
        var relations = (await db.ProfileRelations.AsNoTracking().Where(r => sources.Contains(r.SourceId) && targets.Contains(r.TargetId))
            .Select(r => new { r.SourceId, r.TargetId, r.Kind, r.CreatedAt }).ToListAsync(cancellationToken))
            .ToDictionary(r => (r.SourceId, r.TargetId, r.Kind == RelationKind.Follow ? ProfileChangeKind.Follow : ProfileChangeKind.Block), r => r.CreatedAt);
        var events = changes.Select(c =>
        {
            if (c.Kind == ProfileChangeKind.Profile)
                return new ProfileChangeEvent(c.Id, c.Kind, c.ProfileId, null, null, null, cards.GetValueOrDefault(c.ProfileId));
            var on = relations.TryGetValue((c.ProfileId, c.TargetId, c.Kind), out var since);
            return new ProfileChangeEvent(c.Id, c.Kind, c.ProfileId, c.TargetId, on, on ? since : null, null);
        }).ToList();
        return new ProfileChangePage(events, events.Count == request.Limit ? events[^1].Id : Math.Max(newest, request.After));
    }

    public async Task<byte[]> Handle(GetPictureQuery request, CancellationToken cancellationToken)
    {
        var known = Known(request.Product);
        return await db.ProfilePictures.Where(p => p.Id == request.PictureId && known.Contains(p.ProfileId)).Select(p => p.Data)
            .SingleOrDefaultAsync(cancellationToken) ?? throw DomainException.NotFound("picture-not-found", "There is no such picture.");
    }

    public async Task Handle(SetRelationCommand request, CancellationToken cancellationToken)
    {
        if (request.SourceId == request.TargetId)
            throw DomainException.Invalid("own-profile", "You can't follow or block yourself.");
        var follower = await db.RetryOnConflictAsync(_ => db.InTransactionAsync(async ct =>
        {
            db.ClearChanges();
            await db.LockProfilesAsync(ct);
            return request.On ? await AddAsync(request, ct) : await RemoveAsync(request, ct);
        }, cancellationToken), cancellationToken);
        if (follower is null || await db.CardAsync(request.TargetId, cancellationToken) is not { Sub: { } followed })
            return;
        // At most one a day, whoever else follows: enough to look, and nobody can be flooded.
        await emails.QueueAsync(ReportCase.EveryProduct, followed, NotificationKind.AppActivity, new AppEmailContent(
                follower.DisplayName + " follows you now", "You get this at most once a day. A follow counts in every app.", null,
                new AppEmailAction("See who follows you", app.Value.BuildUrl("/profiles/" + request.TargetId))),
            $"follower:{request.TargetId}:{time.GetUtcNow():yyyy-MM-dd}", cancellationToken);
    }

    /// <returns>The new follower, or null when there is nobody to tell.</returns>
    private async Task<ProfileCard?> AddAsync(SetRelationCommand request, CancellationToken ct)
    {
        var source = await SourceAsync(request, ct);
        var target = await Known(request.Product).AnyAsync(id => id == request.TargetId, ct)
            ? await db.CardAsync(request.TargetId, ct)
            : throw ProfileCards.NotFound();
        List<string> one = [source.Id], other = [target.Id];
        if (request.Kind == RelationKind.Follow)
        {
            // An agent's Team stands for it: a block on the Team is one on the agent.
            one.AddRange(source.TeamId is { } ofSource ? [ofSource] : []);
            other.AddRange(target.TeamId is { } ofTarget ? [ofTarget] : []);
        }
        else if (target.Kind == ProfileKind.Team)
        {
            other.AddRange(await db.Profiles.Where(p => p.WorkspaceId == target.Id && p.Id != target.Id).Select(p => p.Id).ToListAsync(ct));
        }
        var between = await db.ProfileRelations
            .Where(r => one.Contains(r.SourceId) && other.Contains(r.TargetId) || other.Contains(r.SourceId) && one.Contains(r.TargetId)).ToListAsync(ct);
        if (between.Any(r => r.SourceId == source.Id && r.TargetId == target.Id && r.Kind == request.Kind))
            return null;
        if (request.Kind == RelationKind.Follow)
        {
            if (source.Handle is null)
                throw DomainException.Conflict("handle-needed", "Choose a handle first. Whoever you follow sees it.");
            var teams = await db.CardsAsync([.. one.Skip(1), .. other.Skip(1)], ct);
            bool Hidden(ProfileCard card) => card.Hidden || card.TeamId is { } team && teams.GetValueOrDefault(team) is { Hidden: true };
            if (Hidden(source))
                throw DomainException.Forbidden("profile-hidden", "A moderator hid this profile, so it can't follow anyone.");
            if (target.Handle is null || Hidden(target) || between.Any(r => r.Kind == RelationKind.Block))
                throw ProfileCards.NotFound();
        }
        else
        {
            db.ProfileRelations.RemoveRange(between.Where(r => r.Kind == RelationKind.Follow));
        }
        db.ProfileRelations.Add(ProfileRelation.Create(source.Id, target.Id, request.Kind, time.GetUtcNow().UtcDateTime));
        await db.SaveChangesAsync(ct);
        return request.Kind == RelationKind.Follow ? source : null;
    }

    private async Task<ProfileCard?> RemoveAsync(SetRelationCommand request, CancellationToken ct)
    {
        await SourceAsync(request, ct);
        if (await db.ProfileRelations.FirstOrDefaultAsync(
                r => r.SourceId == request.SourceId && r.TargetId == request.TargetId && r.Kind == request.Kind, ct) is { } relation)
        {
            db.ProfileRelations.Remove(relation);
            await db.SaveChangesAsync(ct);
        }
        return null;
    }

    /// <summary>A person the app knows, or an agent of its own. A Team follows and blocks nobody.</summary>
    private async Task<ProfileCard> SourceAsync(SetRelationCommand request, CancellationToken ct)
    {
        if (!await Known(request.Product).AnyAsync(id => id == request.SourceId, ct))
            throw ProfileCards.NotFound();
        var source = await db.CardAsync(request.SourceId, ct);
        return source.Kind == ProfileKind.Person ||
               source.Kind == ProfileKind.Agent && await db.Agents.AnyAsync(a => a.Id == source.Id && a.Product == request.Product, ct)
            ? source
            : throw ProfileCards.NotFound();
    }

    private IQueryable<string> Known(string product) => db.ProfileReaders.Where(r => r.Product == product).Select(r => r.ProfileId);

    /// <summary>The ones that exist and the app doesn't know yet.</summary>
    private Task<string[]> NewAsync(string product, string[] ids, CancellationToken ct) =>
        db.Profiles.Where(p => ids.Contains(p.Id) && !db.ProfileReaders.Any(r => r.ProfileId == p.Id && r.Product == product))
            .Select(p => p.Id).ToArrayAsync(ct);
}

/// <summary>
/// Forgets changes about something that is gone after <see cref="ProfileChange.GoneRetention"/>, and which apps knew it. Run
/// with the other pruning.
/// </summary>
public sealed record PruneProfileChangesCommand : IRequest<int>;

public sealed class PruneProfileChangesCommandHandler(IAccountsDbContext db, TimeProvider time) : IRequestHandler<PruneProfileChangesCommand, int>
{
    public Task<int> Handle(PruneProfileChangesCommand request, CancellationToken cancellationToken) => db.InTransactionAsync(async ct =>
    {
        var cutoff = time.GetUtcNow().UtcDateTime - ProfileChange.GoneRetention;
        var gone = await db.ProfileChanges.Where(c => c.ChangedAt < cutoff && (c.Kind == ProfileChangeKind.Profile
                ? !db.Profiles.Any(p => p.Id == c.ProfileId)
                : !db.ProfileRelations.Any(r => r.SourceId == c.ProfileId && r.TargetId == c.TargetId &&
                                                (r.Kind == RelationKind.Follow) == (c.Kind == ProfileChangeKind.Follow))))
            .ExecuteDeleteAsync(ct);
        await db.ProfileReaders.Where(r => !db.Profiles.Any(p => p.Id == r.ProfileId) && !db.ProfileChanges.Any(c => c.ProfileId == r.ProfileId))
            .ExecuteDeleteAsync(ct);
        return gone;
    }, cancellationToken);
}
