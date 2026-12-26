namespace Accounts.Domain.Moderation;

/// <summary>Internal moderation history. Keep only the removed field names and number of handles, never the content.</summary>
public sealed class ProfileClearance
{
    private ProfileClearance()
    {
    }

    public long Id { get; private set; }

    public string ProfileId { get; private set; } = string.Empty;

    public string? ModeratorAccountId { get; private set; }

    public string Parts { get; private set; } = string.Empty;

    public int HandlesRemoved { get; private set; }

    public string Reason { get; private set; } = string.Empty;

    public DateTime ClearedAt { get; private set; }

    public static ProfileClearance Create(string profileId, string actorId, string parts, int handles, string reason, DateTime now) =>
        new()
        {
            ProfileId = profileId, ModeratorAccountId = actorId, Parts = parts, HandlesRemoved = handles,
            Reason = reason, ClearedAt = now
        };
}
