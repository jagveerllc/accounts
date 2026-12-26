using Accounts.Infrastructure.Persistence;
using FluentAssertions;

namespace Accounts.Tests.Database;

public sealed class LedgerQueueTests
{
    [Fact]
    public async Task Canceled_waiters_leave_the_current_writer_and_unrelated_wallets_alone()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<LedgerQueue> waiting;
        using (await LedgerQueue.EnterAsync("installation", "shared", timeout.Token))
        {
            using var sibling = await LedgerQueue.EnterAsync("installation", "other", timeout.Token);
            using var another = await LedgerQueue.EnterAsync("second", "shared", timeout.Token);
            using var canceled = new CancellationTokenSource();
            var skipped = LedgerQueue.EnterAsync("installation", "shared", canceled.Token);
            waiting = LedgerQueue.EnterAsync("installation", "shared", timeout.Token);
            canceled.Cancel();
            await FluentActions.Invoking(() => skipped).Should().ThrowAsync<OperationCanceledException>();
            waiting.IsCompleted.Should().BeFalse();
        }
        using (await waiting) { }
        using var retry = await LedgerQueue.EnterAsync("installation", "shared", timeout.Token);
    }
}
