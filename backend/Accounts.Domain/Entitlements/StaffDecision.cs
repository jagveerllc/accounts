namespace Accounts.Domain.Entitlements;

/// <summary>Append-only review history for delegated identity and test marketplace decisions.</summary>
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
