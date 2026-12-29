namespace Accounts.Domain.Billing;

/// <summary>One immutable catalog decision. Only baseline and import entries carry a complete release document.</summary>
public sealed class CatalogJournalEntry
{
    public required Guid RequestId { get; init; }
    public required string Scope { get; init; }
    public required string Proposal { get; init; }
    public required int Sequence { get; init; }
    public required string State { get; init; }
    public required string Actor { get; init; }
    public required string Reason { get; init; }
    public required DateTime RecordedAt { get; init; }
    public required string Fingerprint { get; init; }
    public required string Revision { get; init; }
    public string? Document { get; init; }
}
