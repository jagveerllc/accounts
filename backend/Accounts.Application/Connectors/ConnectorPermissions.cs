using System.Text.Json.Nodes;
using Accounts.Domain.Connectors;

namespace Accounts.Application.Connectors;

/// <summary>
/// The permissions that an assistant can be given in each app, and what a workspace needs for each: a person who is more than
/// a Viewer, and features of its plan. The account center explains them (<c>permissions.ts</c>, docs/connectors.md).
/// </summary>
public static class ConnectorPermissions
{
    /// <param name="Viewers">Whether a Viewer's assistant can have it.</param>
    /// <param name="Feature">A feature the workspace's plan needs.</param>
    /// <param name="TeamFeature">One that only a Team's plan needs.</param>
    private sealed record Permission(string Scope, bool Viewers = false, string? Feature = null, string? TeamFeature = null);

    private static readonly Dictionary<string, Permission[]> Products = new()
    {
        ["arxtic"] =
        [
            new("arxtic.read", Viewers: true, Feature: "agents"),
            new("arxtic.comment", Feature: "agents"),
            new("arxtic.suggest", Feature: "agents"),
            new("arxtic.apply", Feature: "agents"),
            new("arxtic.manage", Feature: "agents")
        ],
        ["ayrport"] =
        [
            new("ayrport.read", Viewers: true),
            new("ayrport.write", Feature: "publish_games"),
            new("ayrport.publish", Feature: "publish_games")
        ],
        ["biostox"] =
        [
            new("biostox.read", Viewers: true, Feature: "agents"),
            new("biostox.follow", Viewers: true, Feature: "agents"),
            new("biostox.views", Feature: "agents")
        ],
        ["caxadia"] =
        [
            new("caxadia.read", Viewers: true),
            new("caxadia.drafts", TeamFeature: "team_publishing"),
            new("caxadia.post", TeamFeature: "team_publishing")
        ],
        ["chaox"] =
        [
            new("chaox.read", Viewers: true),
            new("chaox.source"),
            new("chaox.write"),
            new("chaox.run", Feature: "cloud")
        ],
        ["xygnal"] =
        [
            new("xygnal.read", Viewers: true, Feature: "agents"),
            new("xygnal.triage", Feature: "agents"),
            new("xygnal.drafts", Feature: "agents"),
            new("xygnal.outcomes", Feature: "agents")
        ]
    };

    public static bool Has(string productId) => Products.ContainsKey(productId);

    public static IEnumerable<string> Of(string productId) => Products[productId].Select(p => p.Scope);

    /// <summary>Whether an assistant can ask for these together: known ones of one app, each once, and reading among them.</summary>
    public static bool AreValid(string productId, string[] scopes) =>
        Has(productId) && scopes.Contains(productId + ".read") && scopes.Length == scopes.Distinct().Count() &&
        scopes.All(s => s == ConnectorGrant.StayConnected || Of(productId).Contains(s));

    /// <summary>
    /// Those of <paramref name="scopes"/> that the person's role and the plan allow now, or none when only
    /// <see cref="ConnectorGrant.StayConnected"/> is left.
    /// </summary>
    /// <param name="workspace">An entry of the person's <c>workspaces</c> claim.</param>
    /// <param name="features">The app's features in it.</param>
    public static string[] Allowed(string productId, IEnumerable<string> scopes, JsonObject workspace, JsonArray features)
    {
        var viewer = (string?)workspace["role"] == "viewer";
        var team = (string?)workspace["kind"] == "team";
        bool Included(string? feature) => feature == null || features.Any(f => (string?)f == feature);
        var allowed = Products[productId]
            .Where(p => (p.Viewers || !viewer) && Included(p.Feature) && (!team || Included(p.TeamFeature)))
            .Select(p => p.Scope).ToHashSet();
        var left = scopes.Where(s => s == ConnectorGrant.StayConnected || allowed.Contains(s)).ToArray();
        return left.Any(allowed.Contains) ? left : [];
    }
}
