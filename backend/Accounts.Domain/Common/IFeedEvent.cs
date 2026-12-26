namespace Accounts.Domain.Common;

/// <summary>
/// An entry of a feed that products read by ID, each asking for what came after the last one it has. IDs are given
/// when the entry is saved, in commit order, so a reader never skips an entry that was saved late.
/// </summary>
public interface IFeedEvent
{
    long Id { get; }

    void AssignId(long id);
}
