using Accounts.Domain.Common;

namespace Accounts.Domain.Entitlements;

/// <summary>A durable product serving-loss notification. Consumers process IDs in order and may replay safely.</summary>
public sealed class ServingLossEvent : IFeedEvent
{
    private ServingLossEvent() { }

    public long Id { get; private set; }
    public string SourceKey { get; private set; } = string.Empty;
    public string Product { get; private set; } = string.Empty;
    public string WorkspaceId { get; private set; } = string.Empty;
    public DateTime EffectiveAt { get; private set; }
    public DateTime CreatedAt { get; private set; }

    public static ServingLossEvent Create(string sourceKey, string product, string workspaceId,
        DateTime effectiveAt, DateTime createdAt) => new()
    {
        SourceKey = sourceKey, Product = product, WorkspaceId = workspaceId,
        EffectiveAt = effectiveAt, CreatedAt = createdAt
    };

    public void AssignId(long id) => Id = id;
}
