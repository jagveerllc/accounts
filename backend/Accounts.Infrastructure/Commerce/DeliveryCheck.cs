using System.Net;
using System.Net.Http.Json;
using Accounts.Application.Commerce;
using Accounts.Domain.Common;
using Jagveer.Platform.Contracts.Accounts;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Commerce;

/// <summary>A signed quote describes a price. Recheck the buyer's access to this exact version
/// with the designated product immediately before creating or resuming a checkout.</summary>
public sealed class DeliveryCheck(IHttpClientFactory clients, IOptions<MarketplaceOptions> options)
{
    public const string Client = "marketplace-delivery";

    /// <summary>Operator sales address a stable resource or pass. Only the product can resolve
    /// its current contents. A direct purchase by offer ID gets the same check as a storefront link.</summary>
    public async Task RequireAsync(SaleOffer offer, MarketStore.CreatorQuote? quote, string buyer, CancellationToken ct)
    {
        var check = options.Value.DeliveryChecks.GetValueOrDefault(offer.Product);
        if (check is { Valid: true })
        {
            // Use only an operator-pinned TLS endpoint. No redirects, cookies or user access tokens.
            var id = Guid.NewGuid().ToString("N");
            using var request = new HttpRequestMessage(HttpMethod.Post, check.Url)
            {
                Content = JsonContent.Create(new DeliveryCheckRequest(id, offer.Product, offer.Resource,
                    quote is null ? "sale" : offer.Kind, quote is null ? "operator-v1" : quote.Terms.Version, buyer))
            };
            request.Headers.Add(DeliveryCheckRequest.KeyHeader, check.Secret);
            try
            {
                using var client = clients.CreateClient(Client);
                using var response = await client.SendAsync(request, ct);
                if (response.StatusCode == HttpStatusCode.NoContent &&
                    response.Headers.TryGetValues(DeliveryCheckRequest.ReceiptHeader, out var ids) && ids.SequenceEqual([id])) return;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        throw DomainException.Conflict("product-check-required", "The app can't deliver this right now. Go back to it and open the page again before you pay.");
    }
}
