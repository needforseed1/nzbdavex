using System.Reflection;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Services;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Clients.Usenet;

/// <summary>
/// A provider whose connect hangs until the playback deadline must count that
/// as a failure. Otherwise every request after its cooldown waits out the
/// remaining operation budget on it again.
/// </summary>
public class ProviderDeadlineBreakerTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task HalfOpenProbeThatCannotConnectBeforeTheDeadlineRetripsTheProvider()
    {
        await using var primary = MissingProvider();
        var breaker = ExpiredBreaker("backup");
        var connectStarted = Signal();
        await using var backupPool = new ConnectionPool<INntpClient>(1, async ct =>
        {
            connectStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("unreachable");
        });
        using var backup = Provider(backupPool, ProviderType.BackupOnly, breaker, "backup");
        using var client = Client(primary.Provider, backup);
        using var token = PlaybackToken();

        await Assert.ThrowsAnyAsync<Exception>(
            () => client.DecodedBodyAsync("segment", token.Token).WaitAsync(Deadline));

        Assert.True(connectStarted.Task.IsCompleted);
        Assert.True(breaker.IsTripped);
    }

    [Fact]
    public async Task PlayerAbortWhileWaitingForAConnectionDoesNotTripTheProvider()
    {
        await using var primary = MissingProvider();
        var breaker = ExpiredBreaker("backup");
        var connectStarted = Signal();
        await using var backupPool = new ConnectionPool<INntpClient>(1, async ct =>
        {
            connectStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("unreachable");
        });
        using var backup = Provider(backupPool, ProviderType.BackupOnly, breaker, "backup");
        using var client = Client(primary.Provider, backup, attemptTimeout: TimeSpan.FromSeconds(30));
        using var token = PlaybackToken();

        var request = client.DecodedBodyAsync("segment", token.Token);
        await connectStarted.Task.WaitAsync(Deadline);
        token.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(Deadline));
        Assert.False(breaker.IsTripped);
    }

    [Fact]
    public async Task DeadlineOnABusyPoolWithLiveConnectionsDoesNotCountAsAFailure()
    {
        await using var primary = MissingProvider();
        var breaker = new ProviderCircuitBreaker("backup");
        await using var backupPool = new ConnectionPool<INntpClient>(
            1, _ => ValueTask.FromResult<INntpClient>(new MissingClient()));
        using var held = await backupPool.GetConnectionLockAsync(SemaphorePriority.High);
        using var backup = Provider(backupPool, ProviderType.BackupOnly, breaker, "backup");
        using var client = Client(primary.Provider, backup);

        for (var i = 0; i < 3; i++)
        {
            using var token = PlaybackToken();
            await Assert.ThrowsAnyAsync<Exception>(
                () => client.DecodedBodyAsync($"segment-{i}", token.Token).WaitAsync(Deadline));
        }

        Assert.Equal(1, backupPool.LiveConnections);
        Assert.False(breaker.IsTripped);
    }

    private static ProviderCircuitBreaker ExpiredBreaker(string host)
    {
        var breaker = new ProviderCircuitBreaker(host);
        breaker.RecordFailure();
        breaker.RecordFailure();
        breaker.RecordFailure();
        Assert.True(breaker.IsTripped);
        typeof(ProviderCircuitBreaker)
            .GetField("_trippedUntilMs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(breaker, Environment.TickCount64 - 1);
        Assert.False(breaker.IsTripped);
        return breaker;
    }

    private static MissingFixture MissingProvider()
    {
        var pool = new ConnectionPool<INntpClient>(
            1, _ => ValueTask.FromResult<INntpClient>(new MissingClient()));
        return new MissingFixture(pool, Provider(pool, ProviderType.Pooled, new ProviderCircuitBreaker("primary"), "primary"));
    }

    private static MultiConnectionNntpClient Provider(
        ConnectionPool<INntpClient> pool, ProviderType type, ProviderCircuitBreaker breaker, string host) => new(
        pool, type, breaker, host, byteLimit: null, bytesUsedOffset: 0, priority: 0,
        prepOnly: false, prepSpreadEnabled: false);

    private static MultiProviderNntpClient Client(
        MultiConnectionNntpClient primary,
        MultiConnectionNntpClient backup,
        TimeSpan? attemptTimeout = null) => new(
        [primary, backup], new ProviderUsageTracker(),
        providerAttemptTimeout: attemptTimeout ?? TimeSpan.FromMilliseconds(200),
        providerOperationTimeout: attemptTimeout ?? TimeSpan.FromMilliseconds(400));

    private static ContextualCancellationTokenSource PlaybackToken()
    {
        var source = ContextualCancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        source.SetContext(new DownloadPriorityContext { Priority = SemaphorePriority.High });
        return source;
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record MissingFixture(ConnectionPool<INntpClient> Pool, MultiConnectionNntpClient Provider)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Provider.Dispose();
            await Pool.DisposeAsync();
        }
    }

    private sealed class MissingClient : NntpClient
    {
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken ct) =>
            DecodedBodyAsync(segmentId, null, ct);

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken ct)
        {
            callback?.Invoke(ArticleBodyResult.NotRetrieved);
            return Task.FromException<UsenetDecodedBodyResponse>(new UsenetArticleNotFoundException(segmentId));
        }

        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken ct) => Task.CompletedTask;
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken ct) => throw new NotSupportedException();
        public override void Dispose() { }
    }
}
