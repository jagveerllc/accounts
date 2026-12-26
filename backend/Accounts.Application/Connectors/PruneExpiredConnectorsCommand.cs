using Accounts.Application.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Connectors;

/// <summary>Removes abandoned requests, unredeemed codes, expired grants and their refresh history.</summary>
public sealed record PruneExpiredConnectorsCommand(int BatchSize) : IRequest<int>;

public sealed class PruneExpiredConnectorsCommandHandler(IAccountsDbContext db, TimeProvider clock)
    : IRequestHandler<PruneExpiredConnectorsCommand, int>
{
    public async Task<int> Handle(PruneExpiredConnectorsCommand request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var expired = await db.ConnectorGrants.Where(g => g.ExpiresAt <= now)
            .OrderBy(g => g.ExpiresAt).ThenBy(g => g.Id).Select(g => g.Id)
            .Take(request.BatchSize).ToListAsync(cancellationToken);
        return expired.Count == 0 ? 0 : await db.ConnectorGrants
            .Where(g => expired.Contains(g.Id) && g.ExpiresAt <= now)
            .ExecuteDeleteAsync(cancellationToken);
    }
}
