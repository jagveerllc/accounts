using System.Text.Json.Nodes;
using Accounts.Application.Catalog;
using Accounts.Domain.Connectors;

namespace Accounts.Application.Connectors;

/// <summary>One permission policy for each registered product, shared by all instances.</summary>
public sealed class ConnectorPermissions
{
    private readonly Dictionary<string, ConnectorScope[]> products = new(StringComparer.Ordinal);

    internal ConnectorPermissions(ProductCatalog? catalog)
    {
        // Only older descriptors omitted the field. An explicit empty list disables all connector scopes.
        if (catalog == null)
        {
            foreach (var (id, descriptor) in ProductDescriptor.Legacy.Value)
                products[id] = descriptor.ConnectorScopes ?? [];
            return;
        }
        foreach (var product in catalog.Products.Values)
            products[product.ProductId] = product.ConnectorScopes ??
                ProductDescriptor.Legacy.Value.GetValueOrDefault(product.ProductId)?.ConnectorScopes ?? [];
    }

    private ConnectorScope[] Rules(string id) => products.GetValueOrDefault(id) ?? [];
    public bool Has(string productId) => Rules(productId).Length != 0;
    public IEnumerable<string> Of(string productId) => Rules(productId).Select(p => p.Scope);
    public object[] Guide(string productId) =>
        Rules(productId).Select(p => new { p.Scope, p.Label, p.Detail }).ToArray();

    /// <summary>Whether an assistant can ask for these together: known ones of one app, each once, and reading among them.</summary>
    public bool AreValid(string productId, string[] scopes) =>
        Has(productId) && scopes.Contains(productId + ".read") && scopes.Length == scopes.Distinct().Count() &&
        scopes.All(s => s == ConnectorGrant.StayConnected || Of(productId).Contains(s));

    /// <summary>
    /// Those of <paramref name="scopes"/> that the person's role and the plan allow now, or none when only
    /// <see cref="ConnectorGrant.StayConnected"/> is left.
    /// </summary>
    /// <param name="workspace">An entry of the person's <c>workspaces</c> claim.</param>
    /// <param name="features">The app's features in it.</param>
    public string[] Allowed(string productId, IEnumerable<string> scopes, JsonObject workspace, JsonArray features)
    {
        var viewer = (string?)workspace["role"] == "viewer";
        var team = (string?)workspace["kind"] == "team";
        bool Included(string? feature) => feature == null || features.Any(f => (string?)f == feature);
        var allowed = Rules(productId)
            .Where(p => (p.Viewers || !viewer) && Included(p.Feature) && (!team || Included(p.TeamFeature)))
            .Select(p => p.Scope).ToHashSet();
        var left = scopes.Where(s => s == ConnectorGrant.StayConnected || allowed.Contains(s)).ToArray();
        return left.Any(allowed.Contains) ? left : [];
    }
}
