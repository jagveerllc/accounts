using Accounts.Application.Abstractions;
using Accounts.Domain.Accounts;
using Accounts.Domain.Workspaces;
using Jagveer.Platform.Contracts;
using Jagveer.Platform.Runtime.Database;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Workspaces;

/// <summary>A person in the activity log, as they are now (a deleted account is "Deleted account" without email).</summary>
public sealed record ActivityPersonDto(string AccountId, string Name, string Email);

/// <summary>
/// One activity entry. <paramref name="Action"/> is one of the codes in docs/api.md ("Activity");
/// <paramref name="ActorProduct"/> is set when a product made the change through the workspace service API, with or
/// without a person (<paramref name="Actor"/>).
/// </summary>
public sealed record ActivityDto(
    long Id,
    DateTime At,
    string Action,
    ActivityPersonDto? Actor,
    string? ActorProduct,
    ActivityPersonDto? Target,
    string? Subject,
    string? Product,
    string? From,
    string? To);

/// <summary>A workspace's activity log, newest first, for its Owners and Admins.</summary>
public sealed record GetWorkspaceActivityQuery(string AccountId, string WorkspaceRef, string? Cursor, int? Limit)
    : IRequest<ListPage<ActivityDto>>;

public sealed class GetWorkspaceActivityQueryHandler : IRequestHandler<GetWorkspaceActivityQuery, ListPage<ActivityDto>>
{
    private static readonly ListOrder<WorkspaceActivity> Newest = ListOrder<WorkspaceActivity>.ByDescending(a => a.Id);

    private readonly IAccountsDbContext _db;

    public GetWorkspaceActivityQueryHandler(IAccountsDbContext db) => _db = db;

    public async Task<ListPage<ActivityDto>> Handle(GetWorkspaceActivityQuery request, CancellationToken cancellationToken)
    {
        var workspace = await _db.GetForMemberAsync(request.WorkspaceRef, request.AccountId, cancellationToken);
        workspace.RequireManager(request.AccountId);

        var page = await Newest.PageAsync(_db.WorkspaceActivities.AsNoTracking().Where(a => a.WorkspaceId == workspace.Id),
            request.Cursor, request.Limit, cancellationToken);
        var ids = page.Items.SelectMany(a => new[] { a.ActorAccountId, a.TargetAccountId }).OfType<string>().Distinct().ToList();
        var people = await _db.Accounts.AsNoTracking().Where(a => ids.Contains(a.Id))
            .Select(a => new { a.Id, a.Name, a.Email, a.DeletedAt })
            .ToDictionaryAsync(a => a.Id, cancellationToken);

        ActivityPersonDto? Person(string? id)
        {
            if (id is null)
                return null;
            return people.TryGetValue(id, out var p) && p.DeletedAt is null
                ? new ActivityPersonDto(id, p.Name, p.Email)
                : new ActivityPersonDto(id, Account.DeletedName, string.Empty);
        }

        return page.Select(a => new ActivityDto(
            a.Id, DateTime.SpecifyKind(a.At, DateTimeKind.Utc), a.Action, Person(a.ActorAccountId), a.ActorProduct,
            Person(a.TargetAccountId), a.Subject, a.Product, a.From, a.To));
    }
}

/// <summary>
/// Deletes activity entries older than <see cref="Retention"/>, at most <see cref="BatchSize"/> per call. Run by the
/// reservation expiry worker with the other pruning.
/// </summary>
/// <returns>How many entries were deleted.</returns>
public sealed record PruneWorkspaceActivityCommand(int BatchSize = 1000) : IRequest<int>
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(365);
}

public sealed class PruneWorkspaceActivityCommandHandler : IRequestHandler<PruneWorkspaceActivityCommand, int>
{
    private readonly IAccountsDbContext _db;
    private readonly TimeProvider _time;

    public PruneWorkspaceActivityCommandHandler(IAccountsDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task<int> Handle(PruneWorkspaceActivityCommand request, CancellationToken cancellationToken)
    {
        var cutoff = _time.GetUtcNow().UtcDateTime - PruneWorkspaceActivityCommand.Retention;
        var ids = await _db.WorkspaceActivities.Where(a => a.At < cutoff).OrderBy(a => a.At)
            .Select(a => a.Id).Take(request.BatchSize).ToListAsync(cancellationToken);
        if (ids.Count == 0)
            return 0;
        return await _db.WorkspaceActivities.Where(a => ids.Contains(a.Id)).ExecuteDeleteAsync(cancellationToken);
    }
}
