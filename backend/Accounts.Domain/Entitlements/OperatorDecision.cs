namespace Accounts.Domain.Entitlements;

/// <summary>
/// An operator's decision about a new identity or a workspace product. Changes append a new
/// revision, retaining the previous reason and actor. Expiry processing only advances the marker.
/// </summary>
public sealed class OperatorDecision
{
    public Guid Id { get; init; }
    public required string Target { get; init; }
    public required string Scope { get; init; }
    public required string Action { get; init; }
    public required string Actor { get; init; }
    public required string Reason { get; init; }
    public string? Profile { get; init; }
    public bool Override { get; init; }
    /// <summary>Bind delegated retries to the exact original operation and revision.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ReviewFingerprint { get; init; }
    public long Revision { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime? ExpiresAt { get; init; }
    public DateTime? ReplacedAt { get; set; }
    public DateTime? SettledAt { get; set; }
}
