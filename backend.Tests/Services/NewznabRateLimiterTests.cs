using System.Diagnostics;
using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Services;

public class NewznabRateLimiterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledWaitersDoNotDelaySubsequentRequests(bool useTryWait)
    {
        var limiter = new NewznabRateLimiter();
        await limiter.WaitAsync("indexer", 60, CancellationToken.None);
        for (var i = 0; i < 20; i++)
        {
            using var cancellation = new CancellationTokenSource();
            var waiting = useTryWait
                ? limiter.TryWaitAsync("indexer", 60, TimeSpan.FromMinutes(1), cancellation.Token)
                : limiter.WaitAsync("indexer", 60, cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }

        Assert.True(await limiter.TryWaitAsync("indexer", 60, TimeSpan.FromSeconds(2), CancellationToken.None));
    }

    [Fact]
    public async Task WaitBudgetIncludesQueuedTimeAndOtherIndexersRemainIndependent()
    {
        var limiter = new NewznabRateLimiter();
        await limiter.WaitAsync("busy", 1, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var waiting = limiter.WaitAsync("busy", 1, cancellation.Token);
        try
        {
            Assert.True(await limiter.TryWaitAsync("other", 1, TimeSpan.Zero, CancellationToken.None));
            Assert.False(await limiter.TryWaitAsync("busy", 1, TimeSpan.FromMilliseconds(30), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
    }

    [Fact]
    public async Task ConcurrentRequestsStillRespectTheConfiguredSpacing()
    {
        var limiter = new NewznabRateLimiter();
        var elapsed = Stopwatch.StartNew();

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            limiter.WaitAsync("indexer", 600, CancellationToken.None)));

        Assert.True(elapsed.Elapsed >= TimeSpan.FromMilliseconds(490));
    }
}
