namespace Accounts.Domain.Entitlements;

/// <summary>
/// What an operator asked for or decided. A request that waited for a second person has a row of its own, which its decision names
/// as <see cref="Previous"/>. Only the stage of a decision that went to a payment provider changes, when its answer is there.
/// </summary>
public sealed class StaffDecision
{
    public Guid Id { get; init; }
    public Guid? Previous { get; init; }
    public required string Resource { get; init; }
    public required string Action { get; init; }
    public required string Stage { get; init; }
    public required string ActorId { get; init; }
    public required string Target { get; init; }
    public required string Revision { get; init; }
    /// <summary>Original workspace, order or account reference for independent second review, including rejection.</summary>
    public string? ScopeId { get; init; }
    public string? Value { get; init; }
    public required string Reason { get; init; }
    public required string Fingerprint { get; init; }
    public DateTime RecordedAt { get; init; }
}
