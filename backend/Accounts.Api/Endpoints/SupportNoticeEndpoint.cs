using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Accounts.Application.Moderation;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Accounts.Api.Endpoints;

/// <summary>Where Administration sends its notices (<c>Support.DispatchUrl</c>), so that Accounts emails the people they name.</summary>
internal static class SupportNoticeEndpoint
{
    internal static void Map(IEndpointRouteBuilder app, string queue, string key)
    {
        var expected = Encoding.UTF8.GetBytes(key);
        app.MapPost("/internal/support/v1/{instance}/notices", async (string instance, HttpContext http, ISender sender, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            var headers = http.Request.Headers;
            if (instance != queue || headers.ContainsKey("Origin") || headers.ContainsKey("Sec-Fetch-Site") || headers.ContainsKey("Authorization") ||
                !CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(headers["X-Dispatch-Key"].ToString())))
                return Results.NotFound();
            if (!http.Request.HasJsonContentType()) return Results.BadRequest();
            SendSupportNoticeCommand? notice;
            try { notice = await http.Request.ReadFromJsonAsync<SendSupportNoticeCommand>(ct); }
            catch (JsonException) { return Results.BadRequest(); }
            if (notice == null || headers["Idempotency-Key"] != notice.Id.ToString("D")) return Results.BadRequest();
            return await sender.Send(notice, ct) ? Results.NoContent() : Results.UnprocessableEntity();
        }).ExcludeFromDescription().WithMetadata(new RequestSizeLimitAttribute(16 * 1024));
    }
}
