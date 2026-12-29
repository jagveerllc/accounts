namespace Accounts.Domain.Profiles;

/// <summary>Latest effective fact for a profile from one authority. No reporter, case or evidence.</summary>
public sealed class ProfileRestriction
{
    public required string Source { get; init; }
    public required string ProfileId { get; init; }
    public long Position { get; set; }
    public long FeedId { get; set; }
    public bool Hidden { get; set; }
    public DateTime ChangedAt { get; set; }
}

/// <summary>Advances with a whole committed page. Failed acknowledgements can be sent again.</summary>
public sealed class ProfileRestrictionCursor
{
    public required string Source { get; init; }
    public Guid Epoch { get; init; }
    public long Position { get; set; }
    public long Acknowledged { get; set; }
}
