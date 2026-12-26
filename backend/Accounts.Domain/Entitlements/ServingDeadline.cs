namespace Accounts.Domain.Entitlements;

/// <summary>
/// When a workspace's paid right to serve on one Ayrport instance ends, unless it is renewed. Kept with the billing row
/// in the same transaction, under its lock. The event feed records the loss at or after this instant: a renewal before
/// it replaces it, one after it records the loss in between first.
/// </summary>
public sealed class ServingDeadline
{
    public required string InstanceId { get; init; }
    public required string WorkspaceId { get; init; }
    public DateTime Deadline { get; set; }
}
