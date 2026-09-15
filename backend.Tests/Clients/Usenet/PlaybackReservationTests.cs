using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class PlaybackReservationTests
{
    [Fact]
    public async Task FailedPlaybackConnectionCreationRestoresFullBackgroundCapacity()
    {
        var attempts = 0;
        await using var pool = new ConnectionPool<TestConnection>(
            3,
            _ => Interlocked.Increment(ref attempts) == 1
                ? ValueTask.FromException<TestConnection>(new IOException("Connection failed"))
                : ValueTask.FromResult(new TestConnection()),
            highPriorityReserve: 2);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<IOException>(() =>
            pool.GetConnectionLockAsync(SemaphorePriority.High, timeout.Token));

        using var first = await pool.GetConnectionLockAsync(SemaphorePriority.Low, timeout.Token);
        using var second = await pool.GetConnectionLockAsync(SemaphorePriority.Low, timeout.Token);
        using var third = await pool.GetConnectionLockAsync(SemaphorePriority.Low, timeout.Token);
        Assert.Equal(3, pool.ActiveConnections);
    }

    [Fact]
    public async Task DestroyingLastPlaybackLeaseRestoresFullBackgroundCapacity()
    {
        await using var pool = new ConnectionPool<TestConnection>(
            3, _ => ValueTask.FromResult(new TestConnection()), highPriorityReserve: 2);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var playback = await pool.GetConnectionLockAsync(SemaphorePriority.High, timeout.Token);
        var replaced = playback.Connection;
        using var first = await pool.GetConnectionLockAsync(SemaphorePriority.Low, timeout.Token);
        var secondTask = pool.GetConnectionLockAsync(SemaphorePriority.Low, timeout.Token);
        var thirdTask = pool.GetConnectionLockAsync(SemaphorePriority.Low, timeout.Token);
        Assert.False(secondTask.IsCompleted);
        Assert.False(thirdTask.IsCompleted);

        playback.Replace();
        playback.Dispose();

        using var second = await secondTask;
        using var third = await thirdTask;
        Assert.True(replaced.Disposed);
        Assert.Equal(3, pool.ActiveConnections);
    }

    [Fact]
    public async Task QueuedPlaybackTakesReturnedSlotFromFullIdleBackgroundPool()
    {
        using var gate = new PrioritizedSemaphore(4, 4, highPriorityReserve: 2);
        for (var i = 0; i < 4; i++) await gate.WaitAsync(SemaphorePriority.Low);
        var background = gate.WaitAsync(SemaphorePriority.Low);
        var playback = gate.WaitAsync(SemaphorePriority.High);
        Assert.False(playback.IsCompleted);

        gate.Release(SemaphorePriority.Low);

        await playback.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(background.IsCompleted);
        gate.Release(SemaphorePriority.High);
        await background.WaitAsync(TimeSpan.FromSeconds(2));
        for (var i = 0; i < 4; i++) gate.Release(SemaphorePriority.Low);
    }

    [Fact]
    public async Task CancellingLastQueuedPlaybackRestoresBackgroundAdmission()
    {
        using var gate = new PrioritizedSemaphore(4, 4, highPriorityReserve: 2);
        using var cancellation = new CancellationTokenSource();
        for (var i = 0; i < 4; i++) await gate.WaitAsync(SemaphorePriority.Low);
        var background = gate.WaitAsync(SemaphorePriority.Low);
        var playback = gate.WaitAsync(SemaphorePriority.High, cancellation.Token);
        Assert.Equal(2, gate.GetAllowedCount(SemaphorePriority.Low));

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => playback);
        Assert.Equal(4, gate.GetAllowedCount(SemaphorePriority.Low));
        gate.Release(SemaphorePriority.Low);
        await background.WaitAsync(TimeSpan.FromSeconds(2));
        for (var i = 0; i < 4; i++) gate.Release(SemaphorePriority.Low);
    }

    [Fact]
    public async Task CapacityReductionDrainsExistingLeasesBeforeAdmittingWaiters()
    {
        using var gate = new PrioritizedSemaphore(4, 4, highPriorityReserve: 2);
        for (var i = 0; i < 4; i++) await gate.WaitAsync(SemaphorePriority.Low);
        gate.UpdateMaxAllowed(2);
        var playback = gate.WaitAsync(SemaphorePriority.High);
        var background = gate.WaitAsync(SemaphorePriority.Low);

        gate.Release(SemaphorePriority.Low);
        gate.Release(SemaphorePriority.Low);
        Assert.False(playback.IsCompleted);
        Assert.False(background.IsCompleted);
        Assert.Equal(0, gate.GetAvailableCount(SemaphorePriority.High));

        gate.Release(SemaphorePriority.Low);
        await playback.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(background.IsCompleted);
        gate.Release(SemaphorePriority.High);
        await background.WaitAsync(TimeSpan.FromSeconds(2));
        gate.Release(SemaphorePriority.Low);
        gate.Release(SemaphorePriority.Low);
        Assert.Equal(2, gate.GetAvailableCount(SemaphorePriority.Low));
    }

    [Fact]
    public async Task CapacityIncreaseWakesAllAdmissibleBackgroundWaitersDuringPlayback()
    {
        using var gate = new PrioritizedSemaphore(2, 2, highPriorityReserve: 2);
        await gate.WaitAsync(SemaphorePriority.High);
        await gate.WaitAsync(SemaphorePriority.Low);
        var first = gate.WaitAsync(SemaphorePriority.Low);
        var second = gate.WaitAsync(SemaphorePriority.Low);
        var third = gate.WaitAsync(SemaphorePriority.Low);

        gate.UpdateMaxAllowed(5);

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(third.IsCompleted);
        Assert.Equal(1, gate.GetAvailableCount(SemaphorePriority.High));
        gate.Release(SemaphorePriority.High);
        await third.WaitAsync(TimeSpan.FromSeconds(2));
        for (var i = 0; i < 4; i++) gate.Release(SemaphorePriority.Low);
        Assert.Equal(5, gate.GetAvailableCount(SemaphorePriority.Low));
    }

    [Fact]
    public async Task CancellationRacingPlaybackAdmissionDoesNotLeakPriorityOwnership()
    {
        for (var iteration = 0; iteration < 100; iteration++)
        {
            using var gate = new PrioritizedSemaphore(2, 2, highPriorityReserve: 1);
            using var cancellation = new CancellationTokenSource();
            await gate.WaitAsync(SemaphorePriority.Low);
            await gate.WaitAsync(SemaphorePriority.Low);
            var playback = gate.WaitAsync(SemaphorePriority.High, cancellation.Token);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancel = Task.Run(async () =>
            {
                await start.Task;
                cancellation.Cancel();
            });
            var release = Task.Run(async () =>
            {
                await start.Task;
                gate.Release(SemaphorePriority.Low);
            });

            start.SetResult();
            await Task.WhenAll(cancel, release).WaitAsync(TimeSpan.FromSeconds(2));
            try
            {
                await playback.WaitAsync(TimeSpan.FromSeconds(2));
                gate.Release(SemaphorePriority.High);
            }
            catch (OperationCanceledException)
            {
                Assert.True(cancellation.IsCancellationRequested);
            }

            gate.Release(SemaphorePriority.Low);
            Assert.Equal(2, gate.GetAvailableCount(SemaphorePriority.Low));
            Assert.Equal(2, gate.GetAvailableCount(SemaphorePriority.High));
        }
    }

    [Fact]
    public async Task AlreadyCancelledPlaybackCannotAcquireOrActivateReservation()
    {
        using var gate = new PrioritizedSemaphore(4, 4, highPriorityReserve: 2);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            gate.WaitAsync(SemaphorePriority.High, cancellation.Token));

        Assert.Equal(4, gate.GetAvailableCount(SemaphorePriority.Low));
        Assert.Equal(4, gate.GetAvailableCount(SemaphorePriority.High));
    }

    private sealed class TestConnection : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
}
