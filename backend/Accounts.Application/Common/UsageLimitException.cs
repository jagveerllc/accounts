namespace Accounts.Application.Common;

/// <summary>
/// The usage pool can't cover a reservation (saas-design.md 12.5 step 4). The API answers 402 with the problem
/// <c>usage-limit</c> and links to the workspace's usage and upgrade pages.
/// </summary>
public sealed class UsageLimitException : Exception
{
    public UsageLimitException(string workspaceId, string product, long requestedMicros, long availableMicros)
        : this(workspaceId, product, requestedMicros, availableMicros,
            "Usage limit reached. Add credit or upgrade the workspace's plan to continue.")
    {
    }

    private UsageLimitException(string workspaceId, string product, long requestedMicros, long availableMicros, string message)
        : base(message)
    {
        WorkspaceId = workspaceId;
        Product = product;
        RequestedMicros = requestedMicros;
        AvailableMicros = availableMicros;
    }

    /// <summary>A Team without a paid plan, where the member's own included usage (<paramref name="availableMicros"/>) ran out too.</summary>
    public static UsageLimitException OwnUsage(string workspaceId, string product, long requestedMicros, long availableMicros) =>
        new(workspaceId, product, requestedMicros, availableMicros,
            "Your own included usage, which a team on Free uses, can't cover this. Add credit to the team or choose a plan for it to continue.");

    public string WorkspaceId { get; }

    public string Product { get; }

    public long RequestedMicros { get; }

    public long AvailableMicros { get; }
}
