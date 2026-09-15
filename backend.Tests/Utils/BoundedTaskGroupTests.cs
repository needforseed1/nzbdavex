using System.Collections.Concurrent;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Tests.Utils;

public class BoundedTaskGroupTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task FailureCancelsSiblingsAndWaitsForTheirCleanupBeforeReturning()
    {
        var siblingStarted = Signal();
        var cleanupStarted = Signal();
        var allowCleanup = Signal();
        var cleanedUp = false;
        var started = new ConcurrentQueue<int>();
        var failure = new IOException("First archive failed");

        var group = BoundedTaskGroup.RunAsync<int, int>([0, 1, 2, 3], async (item, token) =>
        {
            started.Enqueue(item);
            if (item == 0)
            {
                await siblingStarted.Task;
                throw failure;
            }

            siblingStarted.TrySetResult();
            try
            {
                await Task.Delay(System.Threading.Timeout.Infinite, token);
                return item;
            }
            finally
            {
                cleanupStarted.TrySetResult();
                await allowCleanup.Task;
                cleanedUp = true;
            }
        }, 2, CancellationToken.None);

        try
        {
            await cleanupStarted.Task.WaitAsync(Timeout);
            Assert.False(group.IsCompleted);
            Assert.False(cleanedUp);
            Assert.Equal([0, 1], started.ToArray());
        }
        finally
        {
            allowCleanup.TrySetResult();
        }

        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => group.WaitAsync(Timeout)));
        Assert.True(cleanedUp);
        Assert.Equal([0, 1], started.ToArray());
    }

    [Fact]
    public async Task CallerCancellationDrainsDelayedCooperativeCleanup()
    {
        using var cancellation = new CancellationTokenSource();
        var started = Signal();
        var cleanupStarted = Signal();
        var allowCleanup = Signal();
        var invocations = 0;
        var cleanedUp = false;
        var group = BoundedTaskGroup.RunAsync<int, int>([0, 1], async (item, token) =>
        {
            Interlocked.Increment(ref invocations);
            started.TrySetResult();
            try
            {
                await Task.Delay(System.Threading.Timeout.Infinite, token);
                return item;
            }
            finally
            {
                cleanupStarted.TrySetResult();
                await allowCleanup.Task;
                cleanedUp = true;
            }
        }, 1, cancellation.Token);

        try
        {
            await started.Task.WaitAsync(Timeout);
            await cancellation.CancelAsync();
            await cleanupStarted.Task.WaitAsync(Timeout);
            Assert.False(group.IsCompleted);
            Assert.Equal(1, invocations);
        }
        finally
        {
            allowCleanup.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => group.WaitAsync(Timeout));
        Assert.True(cleanedUp);
        Assert.Equal(1, invocations);
    }

    [Fact]
    public async Task SuccessOverlapsUpToTheLimitAndPreservesInputOrder()
    {
        var releases = Enumerable.Range(0, 5).Select(_ => Signal()).ToArray();
        var starts = Enumerable.Range(0, 5).Select(_ => Signal()).ToArray();
        var active = 0;
        var peak = 0;
        var group = BoundedTaskGroup.RunAsync(Enumerable.Range(0, 5).ToArray(), async (item, token) =>
        {
            var current = Interlocked.Increment(ref active);
            lock (starts) peak = Math.Max(peak, current);
            starts[item].TrySetResult();
            try
            {
                await releases[item].Task.WaitAsync(token);
                return item * 10;
            }
            finally { Interlocked.Decrement(ref active); }
        }, 2, CancellationToken.None);

        try
        {
            await Task.WhenAll(starts[0].Task, starts[1].Task).WaitAsync(Timeout);
            Assert.False(starts[2].Task.IsCompleted);
            // Complete the second item first: its worker should admit the next
            // item without waiting for the first, while preserving result order.
            releases[1].SetResult();
            await starts[2].Task.WaitAsync(Timeout);
            Assert.False(starts[3].Task.IsCompleted);
            Assert.False(group.IsCompleted);
        }
        finally
        {
            foreach (var release in releases) release.TrySetResult();
        }

        Assert.Equal([0, 10, 20, 30, 40], await group.WaitAsync(Timeout));
        Assert.Equal(2, peak);
        Assert.Equal(0, active);
    }

    [Fact]
    public async Task SynchronousFactoryFailureDoesNotStartOtherWork()
    {
        var started = new List<int>();
        var failure = new InvalidOperationException("Processor construction failed");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            BoundedTaskGroup.RunAsync<int, int>([0, 1, 2], (item, _) =>
            {
                started.Add(item);
                throw failure;
            }, 3, CancellationToken.None));

        Assert.Same(failure, error);
        Assert.Equal([0], started);
    }

    [Fact]
    public async Task AlreadyCancelledJobDoesNotConstructProcessors()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var invoked = false;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BoundedTaskGroup.RunAsync<int, int>([0], (item, _) =>
            {
                invoked = true;
                return Task.FromResult(item);
            }, 1, cancellation.Token));

        Assert.False(invoked);
    }
}
