using Accounts.Application.Abstractions;
using Accounts.Domain.Moderation;
using Accounts.Application.Profiles;
using Microsoft.Extensions.Options;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Moderation;

/// <summary>
/// Deletes the copy, the pictures and the reports of cases that closed more than <see cref="ReportCase.CopyRetention"/> ago.
/// The case and its decisions stay. Run with the other pruning.
/// </summary>
/// <returns>How many cases it was.</returns>
public sealed record PruneReportsCommand(int BatchSize = 100) : IRequest<int>;

public sealed class PruneReportsCommandHandler(IAccountsDbContext db, TimeProvider time, IOptions<ProfileSupportOptions> support) : IRequestHandler<PruneReportsCommand, int>
{
    public Task<int> Handle(PruneReportsCommand request, CancellationToken cancellationToken) =>
        support.Value.LegacyDisabled ? Task.FromResult(0) : db.InTransactionAsync(async ct =>
    {
        db.ClearChanges();
        var cutoff = time.GetUtcNow().UtcDateTime - ReportCase.CopyRetention;
        var cases = await db.ReportCases.Where(c => c.ClosedAt < cutoff && c.Url != null)
            .OrderBy(c => c.ClosedAt).ThenBy(c => c.Id).Take(request.BatchSize).ToListAsync(ct);
        if (cases.Count == 0)
            return 0;
        foreach (var old in cases)
            old.DeleteCopy();
        // First: a case that someone reports again meanwhile fails here, and is no longer old in the next round.
        await db.SaveChangesAsync(ct);
        var ids = cases.Select(c => c.Id).ToList();
        await db.ReportImages.Where(i => ids.Contains(i.CaseId)).ExecuteDeleteAsync(ct);
        await db.Reports.Where(r => ids.Contains(r.CaseId)).ExecuteDeleteAsync(ct);
        return cases.Count;
    }, cancellationToken);
}
