using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Email;
using Accounts.Application.Entitlements;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Moderation;
using Accounts.Domain.Workspaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Profiles;

public enum ProfilePart
{
    Name,
    Picture,
    Bio,
    Links
}

/// <summary>A profile as it is now, for a moderator.</summary>
public sealed record GetProfileForModeratorQuery(string Sub, string ProfileId) : IRequest<ProfileDto>;

/// <summary>
/// A moderator takes parts of a profile away, when hiding all of it would be too much. The Owners and Admins get the reason in a
/// notice.
/// </summary>
/// <param name="Parts">A Team's and an agent's name isn't one: hide the profile or the agent instead.</param>
/// <param name="Handles">
/// Which handles to take back, the current one or earlier ones, which still lead to the profile. They are nobody's for good.
/// Without its current one, the person or Team can choose another.
/// </param>
public sealed record ClearProfileCommand(
    string Sub, string AccountId, string ProfileId, IReadOnlyList<ProfilePart> Parts, IReadOnlyList<string> Handles, string Reason)
    : IRequest<ProfileDto>
{
    // Never bound from HTTP. Set only by the independent approval path in IdentityResource.
    internal Guid? ReviewId { get; init; }
}

public sealed class ClearProfileCommandValidator : AbstractValidator<ClearProfileCommand>
{
    public ClearProfileCommandValidator()
    {
        RuleFor(c => c.Parts).Must((c, parts) => parts.Count + c.Handles.Count > 0).WithMessage("Choose what to take away.");
        RuleForEach(c => c.Parts).IsInEnum();
        RuleFor(c => c.Reason).NotEmpty().MaximumLength(ReportDecision.ReasonMaxLength);
    }
}

public sealed class ModerateProfileHandlers(
    IAccountsDbContext db, OperatorAccess operators, Handles handles, IOptions<AppOptions> app, TimeProvider time,
    ILogger<ModerateProfileHandlers> logger) :
    IRequestHandler<GetProfileForModeratorQuery, ProfileDto>,
    IRequestHandler<ClearProfileCommand, ProfileDto>
{
    public Task<ProfileDto> Handle(GetProfileForModeratorQuery request, CancellationToken cancellationToken)
    {
        operators.RequireOperator(request.Sub);
        return db.DescribeAsync(request.ProfileId, time.GetUtcNow().UtcDateTime, cancellationToken);
    }

    public async Task<ProfileDto> Handle(ClearProfileCommand request, CancellationToken cancellationToken)
    {
        if (request.ReviewId is not { } review) operators.RequireOperator(request.Sub);
        else if (!await db.StaffDecisions.AnyAsync(d => (d.Id == review || d.Previous == review) && d.Stage == "approved" &&
                     d.Resource == "profiles" && d.Target == request.ProfileId && d.ActorId == request.AccountId &&
                     (d.Action == "clear" || d.Action == "reclaim"), cancellationToken))
            throw DomainException.Forbidden("administration-denied", "A matching profile approval is required.");
        var now = time.GetUtcNow().UtcDateTime;
        await db.RetryOnConflictAsync(_ => db.InTransactionAsync(async ct =>
        {
            db.ClearChanges();
            var card = await db.CardAsync(request.ProfileId, ct);
            var profile = await db.Profiles.SingleAsync(p => p.Id == card.Id, ct);
            var workspace = await db.Workspaces.Include(w => w.Members).SingleAsync(w => w.Id == profile.WorkspaceId, ct);
            if (workspace.FindMember(request.AccountId) is not null)
                throw DomainException.Forbidden("own-content", "You can't decide about your own content or your team's.");

            var parts = request.Parts.ToHashSet();
            profile.Describe(
                parts.Contains(ProfilePart.Name) ? null : profile.Name, parts.Contains(ProfilePart.Bio) ? null : profile.Bio,
                parts.Contains(ProfilePart.Links) ? null : profile.Links);
            var takenBack = await db.Handles.Where(h => h.ProfileId == card.Id && request.Handles.Contains(h.Name)).OrderBy(h => h.Name).ToListAsync(ct);
            foreach (var handle in takenBack)
                handle.TakeBack(request.ReviewId);
            if (takenBack.Exists(h => h.Name == card.Handle))
            {
                if (workspace.Agents.FirstOrDefault(a => a.Id == card.Id) is { } agent)
                    workspace.ChangeAgentHandle(agent, null, now);
                else if (card.Kind != ProfileKind.Agent)
                    workspace.TakeHandleBack(await handles.RandomAsync(workspace.IsPersonal ? "personal" : "team", ct), now);
            }
            if (parts.Contains(ProfilePart.Picture))
            {
                await db.LockProfilesAsync(ct);
                await db.ProfilePictures.Where(p => p.ProfileId == card.Id).ExecuteDeleteAsync(ct);
                profile.Show(null);
            }
            string[] removed = [.. takenBack.Select(h => "@" + h.Name), .. parts.Order().Select(p => p.ToString().ToLowerInvariant())];
            var what = card.Kind switch
            {
                ProfileKind.Person => "Your profile",
                ProfileKind.Team => $"{card.Name}'s profile",
                _ => $"The profile of your agent {card.Name}"
            };
            var content = new AppEmailContent(
                what + " was changed by a moderator",
                $"Removed: {string.Join(", ", removed)}.\n\n{request.Reason.Trim()}",
                null, new AppEmailAction("Open the profile", app.Value.BuildUrl("/profiles/" + card.Id)));
            var receipt = request.ReviewId?.ToString("N") ?? now.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            db.NotificationEmails.AddRange(workspace.Members.Where(m => m.Role.CanManageMembers()).Select(m => NotificationEmail.FromApp(
                NotificationKind.AppNotice, ReportCase.EveryProduct, m.AccountId, $"profile-cleared:{card.Id}:{receipt}:{m.AccountId}",
                JsonSerializer.Serialize(content), now)));
            db.ProfileClearances.Add(ProfileClearance.Create(card.Id, request.AccountId, string.Join(",", parts.Order()),
                takenBack.Count, request.Reason.Trim(), now));
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Moderator {ModeratorId} cleared {Parts} of profile {ProfileId}", request.AccountId, removed, card.Id);
            return true;
        }, cancellationToken), cancellationToken);
        return await db.DescribeAsync(request.ProfileId, now, cancellationToken);
    }
}
