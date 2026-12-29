using System.Net;
using System.Net.Http.Json;
using Accounts.Application.Commerce;
using Accounts.Domain.Common;
using Microsoft.Extensions.Options;

namespace Accounts.Infrastructure.Commerce;

/// <summary>A signed quote describes a price. Recheck the buyer's access to this exact version
/// with the designated product immediately before creating or resuming a checkout.</summary>
public sealed class DeliveryCheck(IHttpClientFactory clients, IOptions<MarketplaceOptions> options)
{
    public const string Client = "marketplace-delivery";

    public async Task RequireAsync(MarketStore.CreatorQuote quote, string buyer, CancellationToken ct)
    {
        var offer = quote.Offer;
        if (options.Value.DeliveryChecks.TryGetValue(offer.Product, out var check) && check.Valid)
        {
            // Use only an operator-pinned TLS endpoint. No redirects, cookies or user access tokens.
            var id = Guid.NewGuid().ToString("N");
            using var request = new HttpRequestMessage(HttpMethod.Post, check.Url)
            {
                Content = JsonContent.Create(new
                {
                    id, offer.Product, offer.Resource, offer.Kind, quote.Terms.Version, subject = buyer
                })
            };
            request.Headers.Add("X-Delivery-Key",check.Secret);
            try
            {
                using var client = clients.CreateClient(Client);
                using var response = await client.SendAsync(request, ct);
                if (response.StatusCode == HttpStatusCode.NoContent &&
                    response.Headers.TryGetValues("X-Delivery-Check", out var ids) && ids.SequenceEqual([id])) return;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        throw DomainException.Conflict("product-check-required","Reopen the title to check delivery before paying.");
    }
}
