using Accounts.Application.Moderation;

namespace Accounts.Api.Startup;

/// <summary>Run before any worker can send, expire or prune migration material.</summary>
public sealed class LegacyCutoverCheck(IServiceScopeFactory scopes) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<LegacyCutover>().VerifyAsync(ct);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
