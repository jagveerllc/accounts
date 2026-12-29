namespace Accounts.Domain.Profiles;

/// <summary>
/// A handle that someone chose. Nobody else ever gets it: an earlier handle leads to its owner, one that a moderator took
/// back leads nowhere, and of a deleted person's only a hash is left.
/// </summary>
public sealed class TakenHandle
{
    /// <summary>A hash is longer than any handle, so the two can't be mistaken for each other.</summary>
    public const int NameMaxLength = 64;

    /// <summary>The first change is free. After it, a handle stays this long, so that nobody can use up names.</summary>
    public static readonly TimeSpan ChangeInterval = TimeSpan.FromDays(30);

    private TakenHandle()
    {
    }

    public string Name { get; private set; } = string.Empty;

    /// <summary>Whose it is or was. Null once a moderator took it back or its owner was deleted.</summary>
    public string? ProfileId { get; private set; }

    /// <summary>When the owner chose it, the last time.</summary>
    public DateTime TakenAt { get; private set; }

    public static TakenHandle Create(string name, string profileId, DateTime now) =>
        new() { Name = name, ProfileId = profileId, TakenAt = now };

    public void TakeAgain(DateTime now) => TakenAt = now;

    /// <summary>Provenance for a reviewed reclamation. Existing orphans have no safe release path.</summary>
    public Guid? ReclaimedBy { get; private set; }

    public void TakeBack(Guid? decision = null)
    {
        ProfileId = null;
        ReclaimedBy = decision;
    }

    /// <summary>What stays of a deleted person's handle: it can't be read, but nobody can take the handle again.</summary>
    public TakenHandle Scrambled(string hash) => new() { Name = hash, TakenAt = TakenAt };
}
