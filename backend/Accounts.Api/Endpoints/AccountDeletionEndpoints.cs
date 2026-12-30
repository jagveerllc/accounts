using Accounts.Api.Auth;
using Accounts.Application.Accounts;
using Accounts.Domain.Common;

namespace Accounts.Api.Endpoints;

/// <summary>
/// The account-deletion feed (<c>GET /v1/account-deletions?after=&amp;limit=</c>, saas-design.md 12.16): the subjects
/// of deleted accounts in commit order, for every product's service client (<see cref="AuthenticationSetup.AppServicePolicy"/>).
/// A product erases what it holds about each subject, then stores <c>nextCursor</c>.
/// </summary>
public static class AccountDeletionEndpoints
{
    public static void MapAccountDeletionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/account-deletions", async (long? after, int? limit, HttpContext http, AppClients clients,
                AccountDeletionFeed feed, CancellationToken ct) =>
            {
                clients.Product(http.User);
                if (after is < 0 || limit is < 1 or > AccountDeletionFeed.MaxPageSize)
                    throw DomainException.Invalid("validation",
                        $"after must be 0 or more and limit 1 to {AccountDeletionFeed.MaxPageSize}.");
                return await feed.ReadAsync(after ?? 0, limit ?? AccountDeletionFeed.MaxPageSize, ct)
                    ?? throw DomainException.Conflict("deletion-cursor-ahead",
                        "The reader's cursor is ahead of the last account deletion in Accounts.");
            })
            .RequireAuthorization(AuthenticationSetup.AppServicePolicy)
            .WithTags("Account deletion feed");
    }
}
