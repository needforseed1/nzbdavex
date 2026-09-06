using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class PlaybackCreationBacklogTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task IdleReturnCancelsCreationStillWaitingForGlobalAdmission()
    {
        var budget = new ConnectionLifetimeBudget(8, 1);
        var factories = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            4, _ => ValueTask.FromResult(new TrackedConnection(Interlocked.Increment(ref factories))),
            connectionBudget: budget);
        using var timeout = new CancellationTokenSource(Deadline);
        var original = await pool.GetConnectionLockAsync(SemaphorePriority.High, timeout.Token);
        using var occupied = await budget.ReserveCreationAsync(timeout.Token);
        var waiting = pool.GetConnectionLockAsync(SemaphorePriority.High, timeout.Token);
        await WaitUntilAsync(() => budget.ForegroundWaiters == 1, timeout.Token);
        Assert.Equal(1, factories);

        original.Dispose();
        using var reused = await waiting.WaitAsync(Deadline);
        Assert.Equal(1, reused.Connection.Id);
        // A returned socket has satisfied the request. No queued handshake from
        // that request may survive and compete with the next playback request.
        Assert.Equal(0, budget.ForegroundWaiters);
        Assert.Equal(1, factories);
        occupied.Dispose();
        using var followingAdmission = await budget.ReserveCreationAsync(timeout.Token);
        Assert.Equal(1, factories);
        Assert.Equal(1, pool.LiveConnections);
        Assert.Equal(0, pool.PendingAcquisitions);
    }

    [Fact]
    public async Task RepeatedIdleReuseCannotExceedSixteenStartedHandshakesInOnePool()
    {
        var releaseHandshakes = Signal();
        var factories = 0;
        var startedHandshakes = 0;
        var budget = new ConnectionLifetimeBudget(128, 64);
        await using var pool = new ConnectionPool<TrackedConnection>(64, async ct =>
        {
            var id = Interlocked.Increment(ref factories);
            if (id != 1)
            {
                Interlocked.Increment(ref startedHandshakes);
                await releaseHandshakes.Task.WaitAsync(ct);
            }
            return new TrackedConnection(id);
        }, connectionBudget: budget);
        using var timeout = new CancellationTokenSource(Deadline);
        var borrowed = await pool.GetConnectionLockAsync(SemaphorePriority.High, timeout.Token);
        try
        {
            for (var turn = 0; turn < 32; turn++)
            {
                var waiting = pool.GetConnectionLockAsync(SemaphorePriority.High, timeout.Token);
                if (turn < 16)
                {
                    var expected = turn + 1;
                    await WaitUntilAsync(() => Volatile.Read(ref startedHandshakes) >= expected, timeout.Token);
                }
                borrowed.Dispose();
                borrowed = await waiting.WaitAsync(Deadline);
                Assert.Equal(1, borrowed.Connection.Id);
            }
            Assert.Equal(16, startedHandshakes);
            Assert.Equal(16, budget.ActiveCreations);
            Assert.Equal(1, pool.LiveConnections);
            Assert.Equal(0, pool.PendingAcquisitions);
        }
        finally
        {
            borrowed.Dispose();
            releaseHandshakes.TrySetResult();
        }
        await pool.DisposeAsync();
        Assert.Equal(0, budget.ActiveCreations);
        Assert.Equal(0, budget.ReservedConnections);
    }

    [Fact]
    public async Task AlreadyStartedHandshakeSurvivesIdleReturnAndFormerCallerCancellation()
    {
        var started = Signal();
        var release = Signal();
        var factories = 0;
        var budget = new ConnectionLifetimeBudget(8, 4);
        await using var pool = new ConnectionPool<TrackedConnection>(2, async ct =>
        {
            var id = Interlocked.Increment(ref factories);
            if (id == 2)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
                ct.ThrowIfCancellationRequested();
            }
            return new TrackedConnection(id);
        }, connectionBudget: budget);
        using var timeout = new CancellationTokenSource(Deadline);
        using var formerCaller = new CancellationTokenSource();
        var original = await pool.GetConnectionLockAsync(SemaphorePriority.High, timeout.Token);
        var waiting = pool.GetConnectionLockAsync(SemaphorePriority.High, formerCaller.Token);
        await started.Task.WaitAsync(Deadline);
        original.Dispose();
        using var reused = await waiting.WaitAsync(Deadline);
        Assert.Equal(1, reused.Connection.Id);
        formerCaller.Cancel();

        // The started handshake still has genuine demand. Its former caller's
        // cancellation must neither kill it nor release its creation slot early.
        var next = pool.GetConnectionLockAsync(SemaphorePriority.High, timeout.Token);
        await WaitUntilAsync(() => pool.PendingAcquisitions == 1, timeout.Token);
        Assert.Equal(1, budget.ActiveCreations);
        release.TrySetResult();
        using var grown = await next.WaitAsync(Deadline);
        Assert.Equal(2, grown.Connection.Id);
        Assert.Equal(2, factories);
        Assert.Equal(2, pool.LiveConnections);
        Assert.Equal(0, budget.ActiveCreations);
        Assert.False(grown.Connection.Disposed);
    }

    [Fact]
    public async Task CancellingQueuedCreationReleasesAdmissionAndAllowsNextRequest()
    {
        var budget = new ConnectionLifetimeBudget(4, 1);
        var factories = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(2,
            _ => ValueTask.FromResult(new TrackedConnection(Interlocked.Increment(ref factories))),
            connectionBudget: budget);
        using var occupied = await budget.ReserveCreationAsync(CancellationToken.None);
        using var timeout = new CancellationTokenSource(Deadline);
        using var caller = new CancellationTokenSource();
        var waiting = pool.GetConnectionLockAsync(SemaphorePriority.High, caller.Token);
        await WaitUntilAsync(() => budget.ForegroundWaiters == 1, timeout.Token);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Deadline));
        await WaitUntilAsync(() => budget.ForegroundWaiters == 0, timeout.Token);
        Assert.Equal(0, factories);
        Assert.Equal(0, pool.PendingAcquisitions);
        occupied.Dispose();
        using (var next = await pool.GetConnectionLockAsync(SemaphorePriority.High, timeout.Token))
            Assert.Equal(1, next.Connection.Id);
        Assert.Equal(1, factories);
        await pool.DisposeAsync();
        Assert.Equal(0, budget.ActiveCreations);
        Assert.Equal(0, budget.ReservedConnections);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        // Wait for observable admission/factory state, never for a guessed
        // handshake duration. The deadline only bounds a failed test.
        while (!condition()) await Task.Delay(1, ct);
    }

    private sealed class TrackedConnection(int id) : IDisposable
    {
        internal int Id { get; } = id;
        internal bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
}
