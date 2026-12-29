using System.Security.Cryptography;
using System.Text;
using Accounts.Application.Abstractions;
using Accounts.Application.Profiles;
using Accounts.Application.Workspaces;
using MediatR;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Api.Endpoints;

public static class SupportOwnershipEndpoints
{
    private sealed record OwnershipRequest(string? Subject, string? WorkspaceId);

    public static void MapSupportOwnership(this IEndpointRouteBuilder app)
    {
        var settings = app.ServiceProvider.GetRequiredService<IOptions<ProfileSupportOptions>>().Value;
        if (settings.DeletionReceiptKey is { } key) DeletionReceiptEndpoint.Map(app, settings.InstanceId, key);
        if (settings.OwnerKey != null)
        {
            Map("owns", settings.OwnerKey);
            Map("owned", settings.OwnerKey);
        }
        if (settings.ReviewerKey != null) Map("independent", settings.ReviewerKey);
        if (settings.DispatchKey is { } dispatch) SupportNoticeEndpoint.Map(app, settings.InstanceId, dispatch);

        void Map(string operation, string key)
        {
            var expected = Encoding.UTF8.GetBytes(key);
            app.MapPost("/internal/support/v1/{instance}/" + operation, async (string instance, HttpContext context,
                OwnershipRequest request, IAccountsDbContext db, ISender sender, CancellationToken ct) =>
            {
                context.Response.Headers.CacheControl = "private, no-store";
                var headers = context.Request.Headers;
                var supplied = headers["X-Instance-Key"].ToString();
                if (instance != settings.InstanceId || headers.ContainsKey("Origin") || headers.ContainsKey("Sec-Fetch-Site") ||
                    headers.ContainsKey("Authorization") || !CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(supplied)))
                    return Results.NotFound();
                var validSubject = request.Subject is { Length: > 0 and <= 255 } && !request.Subject.Any(char.IsControl);
                var valid = Ids.IsValid(request.WorkspaceId, Ids.Workspace) && validSubject;
                if (operation == "independent")
                    return Results.Ok(new
                    {
                        independent = valid && await sender.Send(new CheckIndependence(request.Subject!, null, request.WorkspaceId), ct)
                    });
                // The people who get the email about a decision can read it and appeal.
                var owned = from w in db.Workspaces.AsNoTracking()
                            join m in db.Members on w.Id equals m.WorkspaceId
                            join a in db.Accounts on m.AccountId equals a.Id
                            where w.DeletedAt == null && (m.Role == WorkspaceRole.Owner || m.Role == WorkspaceRole.Admin) &&
                                a.Sub == request.Subject && a.DeletedAt == null
                            select w.Id;
                if (operation == "owned")
                {
                    if (!validSubject || request.WorkspaceId != null && !valid) return Results.BadRequest();
                    if (request.WorkspaceId != null) owned = owned.Where(id => string.Compare(id, request.WorkspaceId) > 0);
                    var page = await owned.OrderBy(id => id).Take(101).ToArrayAsync(ct);
                    return Results.Ok(new { ids = page.Take(100), more = page.Length > 100 });
                }
                var owner = valid && await owned.AnyAsync(id => id == request.WorkspaceId, ct);
                return Results.Ok(new { owner });
            }).ExcludeFromDescription().WithMetadata(new RequestSizeLimitAttribute(2048));
        }
    }
}
