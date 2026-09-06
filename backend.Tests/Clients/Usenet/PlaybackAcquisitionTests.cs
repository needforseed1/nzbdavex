using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class PlaybackAcquisitionTests
{
    [Fact]
    public async Task WaitingPlaybackReroutesOnlyOnceAnAlternativeBecomesReady()
    {
        var entered = Signal();
        var inspected = Signal();
        var cancelled = Signal();
        var ready = 0;
        await using var pool = new ConnectionPool<INntpClient>(1, async ct =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { cancelled.TrySetResult(); }
            return new StubConnection();
        });
        using var provider = Provider(pool);
        using var caller = new CancellationTokenSource();
        using var priority = Priority(caller.Token);
        using var context = Context(caller.Token, () =>
        {
            inspected.TrySetResult();
            return Volatile.Read(ref ready) == 1;
        });
        var request = provider.DecodedArticleAsync("article", caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await inspected.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(request.IsCompleted);
        Volatile.Write(ref ready, 1);
        var error = await Assert.ThrowsAsync<MultiConnectionNntpClient.ConnectionAcquisitionTimeoutException>(
            () => request.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(error.IsPlaybackReroute);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(caller.IsCancellationRequested);
        Assert.False(provider.IsTripped);
        Assert.Equal(0, pool.PendingAcquisitions);
    }

    [Fact]
    public async Task NoReadyAlternativeAllowsColdConnectionToFinish()
    {
        var release = Signal();
        var inspected = Signal();
        var connection = new StubConnection();
        await using var pool = new ConnectionPool<INntpClient>(1, async ct =>
        {
            await release.Task.WaitAsync(ct);
            return connection;
        });
        using var provider = Provider(pool);
        using var caller = new CancellationTokenSource();
        using var priority = Priority(caller.Token);
        using var context = Context(caller.Token, () => { inspected.TrySetResult(); return false; });
        var request = provider.DecodedArticleAsync("article", caller.Token);
        await inspected.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(request.IsCompleted);
        release.TrySetResult();
        await Assert.ThrowsAsync<UsenetArticleNotFoundException>(() => request);
        Assert.Equal(1, connection.Calls);
        Assert.Equal(1, pool.IdleConnections);
        Assert.Equal(0, connection.Disposals);
    }

    [Fact]
    public async Task SuccessfulAcquisitionWinsEvenIfAlternativeAppearsAtTheSameTime()
    {
        var release = Signal();
        using var acquired = new ManualResetEventSlim();
        var connection = new StubConnection();
        await using var pool = new ConnectionPool<INntpClient>(1, async ct =>
        {
            await release.Task.WaitAsync(ct);
            return connection;
        });
        pool.OnConnectionPoolChanged += (_, _) =>
        {
            if (pool.ActiveConnections == 1) acquired.Set();
        };
        using var provider = Provider(pool);
        using var caller = new CancellationTokenSource();
        using var priority = Priority(caller.Token);
        using var context = Context(caller.Token, () =>
        {
            release.TrySetResult();
            Assert.True(acquired.Wait(TimeSpan.FromSeconds(3)));
            return true;
        });
        await Assert.ThrowsAsync<UsenetArticleNotFoundException>(() =>
            provider.DecodedArticleAsync("article", caller.Token));
        Assert.Equal(1, connection.Calls);
        Assert.Equal(1, pool.IdleConnections);
        Assert.Equal(0, connection.Disposals);
    }

    [Fact]
    public async Task CallerCancellationRetainsCancellationAndObservesTheHandshake()
    {
        var entered = Signal();
        var exited = Signal();
        await using var pool = new ConnectionPool<INntpClient>(1, async ct =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { exited.TrySetResult(); }
            return new StubConnection();
        });
        using var provider = Provider(pool);
        using var caller = new CancellationTokenSource();
        using var priority = Priority(caller.Token);
        using var context = Context(caller.Token, () => false);
        var request = provider.DecodedArticleAsync("article", caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(provider.IsTripped);
        Assert.Equal(0, pool.PendingAcquisitions);
    }

    [Fact]
    public async Task OrdinaryAcquisitionDeadlineRemainsAnOrdinaryTimeout()
    {
        await using var pool = new ConnectionPool<INntpClient>(1, async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new StubConnection();
        });
        using var provider = Provider(pool);
        using var caller = new CancellationTokenSource();
        using var priority = Priority(caller.Token);
        using var context = Context(caller.Token, () => false);
        using var attempt = CancellationTokenContext.SetContext(caller.Token,
            new ProviderAttemptContext(TimeSpan.FromMilliseconds(30), TimeSpan.FromSeconds(5)));
        var error = await Assert.ThrowsAsync<MultiConnectionNntpClient.ConnectionAcquisitionTimeoutException>(() =>
            provider.DecodedArticleAsync("article", caller.Token));
        Assert.False(error.IsPlaybackReroute);
        Assert.False(provider.IsTripped);
    }

    [Fact]
    public async Task CancelledAcquisitionDoesNotWaitForOrLeakLateFactorySuccess()
    {
        var entered = Signal();
        var release = Signal();
        var disposed = Signal();
        var connection = new StubConnection { OnDispose = () => disposed.TrySetResult() };
        await using var pool = new ConnectionPool<INntpClient>(1, async _ =>
        {
            entered.TrySetResult();
            await release.Task; // models a handshake completion racing cancellation
            return connection;
        });
        using var caller = new CancellationTokenSource();
        var acquisition = pool.GetConnectionLockAsync(SemaphorePriority.High, caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        caller.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                acquisition.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(0, pool.LiveConnections);
        }
        finally { release.TrySetResult(); }
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, connection.Disposals);
        Assert.Equal(0, pool.LiveConnections);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static CancellationTokenContext Priority(CancellationToken token) =>
        CancellationTokenContext.SetContext(token, new DownloadPriorityContext { Priority = SemaphorePriority.High });
    private static CancellationTokenContext Context(CancellationToken token, Func<bool> ready) =>
        CancellationTokenContext.SetContext(token, new PlaybackAcquisitionContext(
            ready, GracePeriod: TimeSpan.Zero, PollInterval: TimeSpan.FromMilliseconds(5)));
    private static MultiConnectionNntpClient Provider(ConnectionPool<INntpClient> pool) => new(
        pool, ProviderType.Pooled, new ProviderCircuitBreaker("provider"), "provider",
        null, 0, 0, false, true);

    private sealed class StubConnection : NntpClient
    {
        internal int Calls;
        internal int Disposals;
        internal Action? OnDispose;
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId id, CancellationToken ct) =>
            DecodedArticleAsync(id, null, ct);
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
            SegmentId id, Action<ArticleBodyResult>? done, CancellationToken ct)
        {
            Calls++;
            done?.Invoke(ArticleBodyResult.NotRetrieved);
            return Task.FromException<UsenetDecodedArticleResponse>(new UsenetArticleNotFoundException(id));
        }
        public override Task ConnectAsync(string host, int port, bool ssl, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetStatResponse> StatAsync(SegmentId id, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId id, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId id, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId id, Action<ArticleBodyResult>? done, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken ct) => throw new NotSupportedException();
        public override void Dispose() { Disposals++; OnDispose?.Invoke(); }
    }
}
