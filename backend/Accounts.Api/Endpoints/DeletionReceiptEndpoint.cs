using System.Security.Cryptography;
using System.Text;
using Accounts.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Api.Endpoints;

// Read-only, after the account holder's own authenticated deletion flow. This covers
// Accounts and the issuer. Product erasure, external processors and backups need separate evidence.
internal static class DeletionReceiptEndpoint
{
    private sealed record Inquiry(Guid CaseId, int VerificationRevision, string Subject, DateTimeOffset ReceivedAt);

    internal static void Map(IEndpointRouteBuilder app, string queue, string key)
    {
        var expected = Encoding.UTF8.GetBytes(key);
        app.MapPost("/internal/privacy/v1/{instance}/account-deletion/status", async (string instance,
            HttpContext http, Inquiry request, IAccountsDbContext db, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            var headers = http.Request.Headers;
            if (instance != queue || headers.ContainsKey("Origin") || headers.ContainsKey("Sec-Fetch-Site") ||
                headers.ContainsKey("Authorization") ||
                !CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(headers["X-Processor-Key"].ToString())))
                return Results.NotFound();
            if (request.CaseId == Guid.Empty || request.VerificationRevision < 1 || request.ReceivedAt == default ||
                request.Subject is not { Length: > 0 and <= 255 } || request.Subject.Any(char.IsControl))
                return Results.BadRequest();
            var after = request.ReceivedAt.UtcDateTime;
            var completed = await (from deletion in db.AccountDeletions.AsNoTracking()
                join member in db.Accounts on deletion.AccountId equals member.Id
                where deletion.Sub == request.Subject && member.Sub == request.Subject &&
                    member.DeletedAt >= after && deletion.DeletedAt >= after && deletion.IdentityDeletedAt != null
                select (long?)deletion.Id).SingleOrDefaultAsync(ct);
            var receipt = completed == null ? null : Convert.ToHexStringLower(HMACSHA256.HashData(expected,
                Encoding.UTF8.GetBytes(FormattableString.Invariant(
                    $"deletion/{queue}/{request.CaseId:D}/{request.VerificationRevision}/{completed}"))));
            return Results.Ok(new
            {
                request.CaseId, request.VerificationRevision, status = completed != null ? "fulfilled" : "pending", receipt
            });
        }).ExcludeFromDescription().WithMetadata(new RequestSizeLimitAttribute(2048));
    }
}
