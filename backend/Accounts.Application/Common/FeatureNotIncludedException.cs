namespace Accounts.Application.Common;

/// <summary>
/// The workspace's plan for <see cref="Product"/> doesn't include <see cref="Feature"/> (for example
/// <c>agent_members</c>). The API answers 402 <c>feature-not-included</c> with the feature and a link to upgrade.
/// </summary>
public sealed class FeatureNotIncludedException : Exception
{
    public FeatureNotIncludedException(string workspaceId, string product, string feature, string message)
        : base(message)
    {
        WorkspaceId = workspaceId;
        Product = product;
        Feature = feature;
    }

    public string WorkspaceId { get; }

    public string Product { get; }

    public string Feature { get; }
}
