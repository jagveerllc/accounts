namespace Accounts.Domain.Profiles;

public enum ProfileChangeKind
{
    Profile,
    Follow,
    Block
}

/// <summary>
/// A profile, a follow or a block that changed (<c>GET /v1/profile-changes</c>, saas-design.md 12.19). It says where to look,
/// not what happened: the reader gets the state of that moment, and a newer change of the same thing replaces this one. The
/// context adds these to the save that makes the change, with IDs in commit order.
/// </summary>
public sealed class ProfileChange
{
    /// <summary>
    /// How long one stays about something that is gone. An app that didn't read the list for this long has to start from
    /// the beginning.
    /// </summary>
    public static readonly TimeSpan GoneRetention = TimeSpan.FromDays(90);

    private ProfileChange()
    {
    }

    public long Id { get; private set; }

    public ProfileChangeKind Kind { get; private set; }

    /// <summary>The profile, or who follows or blocks.</summary>
    public string ProfileId { get; private set; } = string.Empty;

    /// <summary>Who is followed or blocked. Empty for a change of the profile itself.</summary>
    public string TargetId { get; private set; } = string.Empty;

    public DateTime ChangedAt { get; private set; }

    public static ProfileChange Of(string profileId, DateTime now) =>
        new() { Kind = ProfileChangeKind.Profile, ProfileId = profileId, ChangedAt = now };

    public static ProfileChange Of(ProfileRelation relation, DateTime now) => new()
    {
        Kind = relation.Kind == RelationKind.Follow ? ProfileChangeKind.Follow : ProfileChangeKind.Block,
        ProfileId = relation.SourceId,
        TargetId = relation.TargetId,
        ChangedAt = now
    };
}

/// <summary>An app that knows a person, a Team or an agent, and so hears what changes about them.</summary>
public sealed class ProfileReader
{
    private ProfileReader()
    {
    }

    public string Product { get; private set; } = string.Empty;

    public string ProfileId { get; private set; } = string.Empty;

    public static ProfileReader Create(string product, string profileId) => new() { Product = product, ProfileId = profileId };
}
