using System.Collections.Concurrent;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class ConnectionPoolLifecycleTests
{
    [Fact]
    public async Task ReplacementRetainsOriginalPlaybackContextAndSpecificCause()
    {
        var events = new ConcurrentQueue<ConnectionPoolLifecycleEvent>();
        await using var pool = Pool(events.Enqueue);
        var playback = new PlaybackRequestDiagnostics(Guid.NewGuid(), "/test", "test", "bytes=0-");
        ConnectionLock<Socket> lease;
        using (PlaybackDiagnosticContext.Begin(playback))
            lease = await pool.GetConnectionLockAsync(SemaphorePriority.High);
        var connection = lease.Connection;
        lease.Replace("body-cancelled");
        lease.Replace(); // A generic finally must not hide the original cause.
        lease.Dispose();
        lease.Dispose();

        var removed = Assert.Single(events, e => e.Event == "removed");
        Assert.Equal("body-cancelled", removed.Reason);
        Assert.Equal(playback.SessionId, removed.SessionId);
        Assert.Equal(playback.RequestId, removed.RequestId);
        Assert.Equal(0, removed.Live);
        Assert.Equal(0, removed.Idle);
        Assert.Equal(1, connection.Disposals);
        Assert.Equal(Assert.Single(events, e => e.Event == "creation-completed").ConnectionId,
            removed.ConnectionId);
    }

    [Fact]
    public async Task OrdinaryReturnsAreSilentAndTrimReportsActualRemoval()
    {
        var events = new ConcurrentQueue<ConnectionPoolLifecycleEvent>();
        await using var pool = Pool(events.Enqueue);
        var lease = await pool.GetConnectionLockAsync(SemaphorePriority.High);
        var socket = lease.Connection;
        lease.Dispose();
        using (var reused = await pool.GetConnectionLockAsync(SemaphorePriority.High))
            Assert.Same(socket, reused.Connection);
        Assert.DoesNotContain(events, e => e.Event == "removed");
        Assert.Single(events, e => e.Event == "creation-started");
        Assert.Single(events, e => e.Event == "creation-completed");

        Assert.Equal(1, pool.TrimIdleConnections(0));
        var removed = Assert.Single(events, e => e.Event == "removed");
        Assert.Equal("idle-trim", removed.Reason);
        Assert.Equal(0, pool.LiveConnections);
        Assert.Equal(1, socket.Disposals);
    }

    [Fact]
    public async Task BrokenObserverCannotLeakSocketOrAcquisitionPermit()
    {
        await using var pool = Pool(_ => throw new InvalidOperationException("observer failed"));
        var lease = await pool.GetConnectionLockAsync(SemaphorePriority.High);
        var socket = lease.Connection;
        lease.Replace("body-cancelled");
        lease.Dispose();
        using var retry = await pool.GetConnectionLockAsync(SemaphorePriority.High)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotSame(socket, retry.Connection);
        Assert.Equal(1, socket.Disposals);
        Assert.Equal(1, pool.LiveConnections);
        Assert.Equal(0, pool.PendingAcquisitions);
    }

    [Fact]
    public async Task FailedFactoryReportsTypeWithoutExceptionMessageAndPreservesFailure()
    {
        var events = new ConcurrentQueue<ConnectionPoolLifecycleEvent>();
        var failure = new IOException("sensitive provider response must not enter lifecycle fields");
        await using var pool = new ConnectionPool<Socket>(1, _ => throw failure,
            onLifecycleEvent: events.Enqueue);
        var actual = await Assert.ThrowsAsync<IOException>(() =>
            pool.GetConnectionLockAsync(SemaphorePriority.High));
        Assert.Same(failure, actual);
        var reported = Assert.Single(events, e => e.Event == "creation-failed");
        Assert.Equal(nameof(IOException), reported.ErrorType);
        Assert.DoesNotContain(failure.Message, reported.ToString());
        Assert.NotNull(reported.ElapsedMs);
        Assert.Equal(0, pool.LiveConnections);
        Assert.Equal(0, pool.InFlightCreations);
    }

    [Fact]
    public async Task LateFactoryRemovalRetainsCancelledRequestAndReleasesReservation()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<Socket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var removed = new TaskCompletionSource<ConnectionPoolLifecycleEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pool = new ConnectionPool<Socket>(1, async _ =>
        {
            entered.TrySetResult();
            return await release.Task;
        }, onLifecycleEvent: e =>
        {
            if (e.Event == "removed") removed.TrySetResult(e);
        });
        var playback = new PlaybackRequestDiagnostics(Guid.NewGuid(), "/test", "test", "bytes=0-");
        using var caller = new CancellationTokenSource();
        Task<ConnectionLock<Socket>> request;
        using (PlaybackDiagnosticContext.Begin(playback))
            request = pool.GetConnectionLockAsync(SemaphorePriority.High, caller.Token);
        var socket = new Socket();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(1, pool.InFlightCreations);
        }
        finally { release.TrySetResult(socket); }

        var removal = await removed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("late-creation-cancelled", removal.Reason);
        Assert.Equal(playback.RequestId, removal.RequestId);
        Assert.Equal(0, removal.InFlight);
        Assert.Equal(1, socket.Disposals);
    }

    private static ConnectionPool<Socket> Pool(Action<ConnectionPoolLifecycleEvent> observer) =>
        new(1, _ => ValueTask.FromResult(new Socket()), onLifecycleEvent: observer);

    private sealed class Socket : IDisposable
    {
        public int Disposals;
        public void Dispose() => Interlocked.Increment(ref Disposals);
    }
}
