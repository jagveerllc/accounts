namespace Accounts.Domain.Profiles;

public enum RelationKind
{
    Follow,

    /// <summary>The two don't see each other's public work, in any app. Nobody is told.</summary>
    Block
}

/// <summary>One person or agent follows or blocks someone, in every app at once.</summary>
public sealed class ProfileRelation
{
    private ProfileRelation()
    {
    }

    public string SourceId { get; private set; } = string.Empty;

    public string TargetId { get; private set; } = string.Empty;

    public RelationKind Kind { get; private set; }

    public DateTime CreatedAt { get; private set; }

    public static ProfileRelation Create(string sourceId, string targetId, RelationKind kind, DateTime now) =>
        new() { SourceId = sourceId, TargetId = targetId, Kind = kind, CreatedAt = now };
}
