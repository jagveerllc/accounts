using Accounts.Application.Abstractions;
using Accounts.Domain.Workspaces;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Workspaces;

// A product can check a known person's independence from an owner. No item, complaint or evidence is sent here.
public sealed record CheckIndependence(string Subject, string? OwnerSubject, string? WorkspaceId) : IRequest<bool>;

public sealed class CheckIndependenceHandler(IAccountsDbContext db) : IRequestHandler<CheckIndependence, bool>
{
    public async Task<bool> Handle(CheckIndependence request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Subject) || request.Subject.Length > 255 ||
            (request.OwnerSubject == null) == (request.WorkspaceId == null) ||
            request.OwnerSubject is { Length: > 255 } || request.WorkspaceId is { Length: > 64 }) return false;

        var applicant = await db.Accounts.Where(a => a.Sub == request.Subject && a.DeletedAt == null)
            .Select(a => a.Id).SingleOrDefaultAsync(ct);
        if (applicant == null) return false;
        var live = db.Workspaces.Where(w => w.DeletedAt == null);
        var workspace = request.OwnerSubject != null
            ? live.Where(w => w.Kind == WorkspaceKind.Personal && w.Members.Any(m => db.Accounts.Any(a =>
                a.Id == m.AccountId && a.Sub == request.OwnerSubject && a.DeletedAt == null)))
            : live.Where(w => w.Id == request.WorkspaceId);
        return await workspace.AnyAsync(w => !w.Members.Any(m => m.AccountId == applicant), ct);
    }
}
