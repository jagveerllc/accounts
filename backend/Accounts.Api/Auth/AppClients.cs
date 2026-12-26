using System.Security.Claims;
using Accounts.Application.Catalog;
using Accounts.Domain.Common;

namespace Accounts.Api.Auth;

/// <summary>
/// The apps' service clients in the identity provider (identity/realm/jagveer.yaml). A client is named after its app,
/// <c>{app}-service</c>, and may call every <c>/v1</c> API, always for that one app of the catalog.
/// </summary>
public sealed class AppClients(ProductCatalog catalog)
{
    /// <summary>The <c>aud</c> of service tokens. The realm puts it into the tokens of the apps' service clients only.</summary>
    public const string Audience = "accounts-api";

    /// <summary>
    /// The app the caller acts for. The rule is the same for every <c>/v1</c> API: 403 <c>unknown-client</c> when the
    /// client is no catalog app's, and an app the request names must be the caller's, trimmed and ignoring case (400
    /// <c>product-required</c> when it is missing, 403 <c>product-mismatch</c> for another).
    /// </summary>
    /// <param name="user">The caller.</param>
    /// <param name="requestedProduct">The app the request names.</param>
    public string Product(ClaimsPrincipal user, string? requestedProduct)
    {
        var product = Product(user);
        if (string.IsNullOrWhiteSpace(requestedProduct))
            throw DomainException.Invalid("product-required", $"Name the product (product={product}).");
        if (!string.Equals(requestedProduct.Trim(), product, StringComparison.OrdinalIgnoreCase))
            throw DomainException.Forbidden("product-mismatch", $"This client acts for {product} only.");
        return product;
    }

    /// <summary>The app the caller acts for, for a request that names none.</summary>
    public string Product(ClaimsPrincipal user) =>
        AuthenticationSetup.ClientId(user) is { } client &&
        catalog.Products.Keys.SingleOrDefault(app => string.Equals(client, app + "-service", StringComparison.Ordinal)) is { } product
            ? product
            : throw DomainException.Forbidden("unknown-client", "This client isn't an app's service client.");
}
