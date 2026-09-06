using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Services;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class PlaybackProviderRoutingTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(2);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlaybackUsesReadyPeerWhenHigherPriorityPoolHasShrunkAndIsBusy(bool cascade)
    {
        await using var busy = await ProviderFixture.Create("busy", 50, 3, 0);
        await using var ready = await ProviderFixture.Create("ready", 5, 5, 10);
        await busy.HoldAll();
        using var client = Client(cascade, busy, ready);
        using var token = PlaybackToken();
        var request = client.DecodedBodyAsync("playback", token.Token);
        try
        {
            Assert.Equal("playback", await ready.Transport.Started.Reader.ReadAsync().AsTask().WaitAsync(Deadline));
            Assert.Equal(0, busy.Transport.BodyCalls);
            Assert.Equal(3, busy.Pool.LiveConnections);
            Assert.Equal(50, busy.Pool.MaxConnections);
        }
        finally
        {
            busy.Transport.Release();
            ready.Transport.Release();
            busy.ReleaseHeld();
        }
        await DisposeResponse(request);
        Assert.Equal(0, busy.Provider.PendingSelections);
        Assert.Equal(0, ready.Provider.PendingSelections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlaybackBurstUsesSparePeerSocketsInsteadOfQueuingOnThreeLiveConnections(bool cascade)
    {
        await using var small = await ProviderFixture.Create("small", 50, 3, 0);
        await using var peer = await ProviderFixture.Create("peer", 5, 5, 10);
        using var client = Client(cascade, small, peer);
        using var token = PlaybackToken();
        var requests = Enumerable.Range(0, 8)
            .Select(i => client.DecodedBodyAsync($"burst-{i}", token.Token)).ToArray();
        try
        {
            await Task.WhenAll(ReadStarted(small.Transport, 3), ReadStarted(peer.Transport, 5)).WaitAsync(Deadline);
            Assert.Equal(3, small.Transport.BodyCalls);
            Assert.Equal(5, peer.Transport.BodyCalls);
            Assert.Equal(0, small.Pool.PendingAcquisitions);
            Assert.Equal(0, peer.Pool.PendingAcquisitions);
        }
        finally
        {
            small.Transport.Release();
            peer.Transport.Release();
        }
        await Task.WhenAll(requests.Select(DisposeResponse));
        Assert.Equal(0, small.Provider.PendingSelections);
        Assert.Equal(0, peer.Provider.PendingSelections);
    }

    [Fact]
    public async Task CascadePriorityStillChoosesPreferredProviderWhenBothHaveReadyCapacity()
    {
        await using var preferred = await ProviderFixture.Create("preferred", 2, 2, 0);
        await using var lower = await ProviderFixture.Create("lower", 20, 20, 10);
        using var client = Client(true, preferred, lower);
        using var token = PlaybackToken();
        var request = client.DecodedBodyAsync("playback", token.Token);
        try
        {
            await ReadStarted(preferred.Transport, 1).WaitAsync(Deadline);
            Assert.Equal(0, lower.Transport.BodyCalls);
        }
        finally
        {
            preferred.Transport.Release();
            lower.Transport.Release();
        }
        await DisposeResponse(request);
    }

    [Fact]
    public async Task UnrelatedHealthWorkCannotHideAnUnacquiredPlaybackReservation()
    {
        await using var preferred = await ProviderFixture.Create("preferred", 2, 2, 0);
        await using var peer = await ProviderFixture.Create("peer", 2, 2, 10);
        // This health socket has no provider-selection reservation. The other
        // socket is already promised to playback that has not acquired it yet.
        using var health = await preferred.Pool.GetConnectionLockAsync(SemaphorePriority.Low);
        preferred.Provider.ReservePending();
        using var client = Client(true, preferred, peer);
        using var token = PlaybackToken();
        var request = client.DecodedBodyAsync("next-playback", token.Token);
        try
        {
            await ReadStarted(peer.Transport, 1).WaitAsync(Deadline);
            Assert.Equal(0, preferred.Transport.BodyCalls);
            Assert.Equal(1, preferred.Pool.ActiveConnections);
            Assert.Equal(1, preferred.Pool.IdleConnections);
            Assert.Equal(1, preferred.Provider.PendingSelections);
        }
        finally
        {
            preferred.Provider.ReleasePending();
            preferred.Transport.Release();
            peer.Transport.Release();
        }
        await DisposeResponse(request);
        Assert.Equal(0, preferred.Provider.PendingSelections);
        Assert.Equal(0, peer.Provider.PendingSelections);
    }

    [Fact]
    public async Task SaturationDoesNotPromoteBackupOrPlaybackIneligibleProviders()
    {
        await using var pooled = await ProviderFixture.Create("pooled", 1, 1, 10);
        await using var backup = await ProviderFixture.Create("backup", 1, 1, 0, ProviderType.BackupOnly);
        await using var statsBackup = await ProviderFixture.Create("stats-backup", 1, 1, 0, ProviderType.BackupAndStats);
        await using var health = await ProviderFixture.Create("health", 1, 1, 0, ProviderType.HealthChecksOnly);
        await using var prep = await ProviderFixture.Create("prep", 1, 1, 0, prepOnly: true);
        await pooled.HoldAll();
        using var client = Client(true, pooled, backup, statsBackup, health, prep);
        using var token = PlaybackToken();
        var pending = ObservePending(pooled.Pool);
        var request = client.DecodedBodyAsync("playback", token.Token);
        try
        {
            await pending.WaitAsync(Deadline);
            Assert.Equal(0, backup.Transport.BodyCalls);
            Assert.Equal(0, statsBackup.Transport.BodyCalls);
            Assert.Equal(0, health.Transport.BodyCalls);
            Assert.Equal(0, prep.Transport.BodyCalls);
            pooled.ReleaseHeld();
            await ReadStarted(pooled.Transport, 1).WaitAsync(Deadline);
        }
        finally
        {
            pooled.ReleaseHeld();
            foreach (var fixture in new[] { pooled, backup, statsBackup, health, prep }) fixture.Transport.Release();
        }
        await DisposeResponse(request);
    }

    [Fact]
    public async Task LowPriorityDirectPrepRetainsItsConfiguredProviderOrder()
    {
        await using var preferred = await ProviderFixture.Create("preferred", 50, 1, 0);
        await using var peer = await ProviderFixture.Create("peer", 5, 5, 10);
        await preferred.HoldAll();
        using var client = Client(true, preferred, peer);
        using var caller = new CancellationTokenSource();
        var pending = ObservePending(preferred.Pool);
        var request = client.DecodedBodyAsync("prep", caller.Token);
        try
        {
            await pending.WaitAsync(Deadline);
            Assert.Equal(0, peer.Transport.BodyCalls);
            preferred.ReleaseHeld();
            await ReadStarted(preferred.Transport, 1).WaitAsync(Deadline);
        }
        finally
        {
            preferred.ReleaseHeld();
            preferred.Transport.Release();
            peer.Transport.Release();
        }
        await DisposeResponse(request);
    }

    [Fact]
    public async Task CancelledPlaybackAcquisitionReleasesItsSelectionAndPoolReservation()
    {
        await using var provider = await ProviderFixture.Create("provider", 1, 1, 0);
        await provider.HoldAll();
        using var client = Client(true, provider);
        using var token = PlaybackToken();
        var pending = ObservePending(provider.Pool);
        var request = client.DecodedBodyAsync("cancelled", token.Token);
        await pending.WaitAsync(Deadline);
        token.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(Deadline));
        Assert.Equal(0, provider.Provider.PendingSelections);
        Assert.Equal(0, provider.Pool.PendingAcquisitions);
        Assert.Equal(1, provider.Pool.ActiveConnections);
        provider.ReleaseHeld();
        Assert.Equal(1, provider.Pool.IdleConnections);

        using var retryToken = PlaybackToken();
        var retry = client.DecodedBodyAsync("retry", retryToken.Token);
        await ReadStarted(provider.Transport, 1).WaitAsync(Deadline);
        provider.Transport.Release();
        await DisposeResponse(retry);
    }

    [Fact]
    public async Task BusyProviderLoadUsesLiveCapacityAndCountsAnExistingAcquisition()
    {
        await using var small = await ProviderFixture.Create("small", 50, 3, 0);
        await using var peer = await ProviderFixture.Create("peer", 5, 5, 10);
        await small.HoldAll();
        await peer.HoldAll();
        using var directCancellation = new CancellationTokenSource();
        var smallPending = ObservePending(small.Pool);
        var directWait = small.Pool.GetConnectionLockAsync(SemaphorePriority.High, directCancellation.Token);
        await smallPending.WaitAsync(Deadline);
        using var client = Client(true, small, peer);
        using var token = PlaybackToken();
        var peerPending = ObservePending(peer.Pool);
        var request = client.DecodedBodyAsync("balanced", token.Token);
        try
        {
            await peerPending.WaitAsync(Deadline);
            Assert.Equal(1, peer.Pool.PendingAcquisitions);
            Assert.Equal(1, small.Pool.PendingAcquisitions);
            peer.ReleaseHeld();
            await ReadStarted(peer.Transport, 1).WaitAsync(Deadline);
        }
        finally
        {
            directCancellation.Cancel();
            small.ReleaseHeld();
            peer.ReleaseHeld();
            small.Transport.Release();
            peer.Transport.Release();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => directWait.WaitAsync(Deadline));
        await DisposeResponse(request);
    }

    [Theory]
    [InlineData("body")]
    [InlineData("article")]
    [InlineData("pipeline-body")]
    [InlineData("pipeline-article")]
    public async Task PeerBecomingReadyReroutesUnstartedPlaybackWhileOriginalHandshakeStaysBlocked(string operation)
    {
        await using var selected = await ProviderFixture.Create("selected", 50, 3, 0);
        await using var peer = await ProviderFixture.Create("peer", 5, 5, 10);
        await selected.HoldAll();
        await peer.HoldAll();
        using var client = Client(true, selected, peer);
        using var token = PlaybackToken();
        var request = Fetch();
        try
        {
            // Both pools were busy at selection; the selected account began
            // creating a socket. Make its peer ready while that stays blocked.
            await selected.GrowthStarted.Task.WaitAsync(Deadline);
            peer.ReleaseHeld();
            await ReadStarted(peer.Transport, 1).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, selected.Transport.BodyCalls);
            Assert.Equal(3, selected.Pool.ActiveConnections);
            peer.Transport.Release();
            var received = await request.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(operation.StartsWith("pipeline") ? ["one", "two", "three"] : new[] { "one" }, received);
            Assert.Equal(0, selected.Provider.PendingSelections);
            Assert.Equal(0, peer.Provider.PendingSelections);
        }
        finally
        {
            token.Cancel();
            selected.ReleaseHeld();
            peer.ReleaseHeld();
            selected.Transport.Release();
            peer.Transport.Release();
        }

        async Task<List<string>> Fetch()
        {
            var received = new List<string>();
            if (operation == "body")
            {
                var response = await client.DecodedBodyAsync("one", token.Token);
                await response.Stream.DisposeAsync();
                received.Add("one");
            }
            else if (operation == "article")
            {
                var response = await client.DecodedArticleAsync("one", token.Token);
                await response.Stream.DisposeAsync();
                received.Add("one");
            }
            else if (operation == "pipeline-body")
            {
                await foreach (var response in client.DecodedBodiesPipelinedAsync(["one", "two", "three"], 3, token.Token))
                {
                    Assert.True(response.Found);
                    received.Add(response.SegmentId);
                    await response.Stream!.DisposeAsync();
                }
            }
            else
            {
                await foreach (var response in client.DecodedArticlesPipelinedAsync(["one", "two", "three"], 3, token.Token))
                {
                    Assert.True(response.Found);
                    received.Add(response.SegmentId);
                    await response.Stream!.DisposeAsync();
                }
            }
            return received;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadyPeerMissingArticleStillChecksDeferredOriginalProviderExactlyOnce(bool originalFound)
    {
        await using var original = await ProviderFixture.Create("original", 50, 3, 0);
        await using var peer = await ProviderFixture.Create("peer", 5, 5, 10);
        await using var backup = await ProviderFixture.Create("backup", 1, 1, 20, ProviderType.BackupOnly);
        original.Transport.ArticleFound = originalFound;
        peer.Transport.ArticleFound = false;
        await original.HoldAll();
        await peer.HoldAll();
        using var client = originalFound ? Client(true, original, peer, backup) : Client(true, original, peer);
        using var token = PlaybackToken();
        var request = client.DecodedBodyAsync("deferred", token.Token);
        try
        {
            await original.GrowthStarted.Task.WaitAsync(Deadline);
            peer.ReleaseHeld();
            await ReadStarted(peer.Transport, 1).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, original.Transport.BodyCalls);
            // The peer was useful for avoiding the acquisition wait, but its
            // completed 430 cannot establish absence on the deferred account.
            original.ReleaseHeld();
            original.Transport.Release();
            peer.Transport.Release();
            if (originalFound)
            {
                var response = await request.WaitAsync(Deadline);
                await using var body = response.Stream;
                var bytes = new byte[3];
                await body.ReadExactlyAsync(bytes);
                Assert.Equal(Encoding.ASCII.GetBytes("ABC"), bytes);
            }
            else
            {
                await Assert.ThrowsAsync<UsenetArticleNotFoundException>(() => request.WaitAsync(Deadline));
            }
            Assert.Equal(1, original.Transport.BodyCalls);
            Assert.Equal(1, peer.Transport.BodyCalls);
            Assert.Equal(0, backup.Transport.BodyCalls);
            Assert.Equal(0, original.Provider.PendingSelections);
            Assert.Equal(0, peer.Provider.PendingSelections);
        }
        finally
        {
            token.Cancel();
            original.ReleaseHeld();
            peer.ReleaseHeld();
            original.Transport.Release();
            peer.Transport.Release();
            backup.Transport.Release();
        }
    }

    private static ContextualCancellationTokenSource PlaybackToken()
    {
        var source = ContextualCancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        source.SetContext(new DownloadPriorityContext { Priority = SemaphorePriority.High });
        return source;
    }

    private static MultiProviderNntpClient Client(bool cascade, params ProviderFixture[] fixtures) => new(
        fixtures.Select(f => f.Provider).ToList(), new ProviderUsageTracker(),
        cascadeEnabled: () => cascade,
        providerAttemptTimeout: TimeSpan.FromSeconds(10), providerOperationTimeout: TimeSpan.FromSeconds(20));

    private static async Task DisposeResponse(Task<UsenetDecodedBodyResponse> request)
    {
        var response = await request.WaitAsync(Deadline);
        await response.Stream.DisposeAsync();
    }

    private static async Task ReadStarted(ControlledBodyClient client, int count)
    {
        for (var i = 0; i < count; i++) await client.Started.Reader.ReadAsync();
    }

    private static Task ObservePending(ConnectionPool<INntpClient> pool)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<ConnectionPoolStats.ConnectionPoolChangedEventArgs>? handler = null;
        handler = (_, _) =>
        {
            if (pool.PendingAcquisitions == 0) return;
            pool.OnConnectionPoolChanged -= handler;
            signal.TrySetResult();
        };
        pool.OnConnectionPoolChanged += handler;
        handler(null, null!);
        return signal.Task;
    }

    private sealed class ProviderFixture : IAsyncDisposable
    {
        public required ConnectionPool<INntpClient> Pool { get; init; }
        public required MultiConnectionNntpClient Provider { get; init; }
        public required ControlledBodyClient Transport { get; init; }
        public required TaskCompletionSource GrowthStarted { get; init; }
        private readonly List<ConnectionLock<INntpClient>> _held = [];

        public static async Task<ProviderFixture> Create(string host, int maximum, int live, int priority,
            ProviderType type = ProviderType.Pooled, bool prepOnly = false)
        {
            var transport = new ControlledBodyClient();
            var creations = 0;
            var blockedGrowth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var growthStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pool = new ConnectionPool<INntpClient>(maximum, async ct =>
            {
                if (Interlocked.Increment(ref creations) > maximum)
                {
                    growthStarted.TrySetResult();
                    await blockedGrowth.Task.WaitAsync(ct);
                }
                return transport;
            });
            await pool.PrewarmAsync(maximum);
            Assert.Equal(maximum - live, pool.TrimIdleConnections(live));
            Assert.Equal(live, pool.LiveConnections);
            return new ProviderFixture
            {
                Pool = pool, Transport = transport, GrowthStarted = growthStarted,
                Provider = new MultiConnectionNntpClient(pool, type, new ProviderCircuitBreaker(host), host,
                    byteLimit: null, bytesUsedOffset: 0, priority, prepOnly, prepSpreadEnabled: false),
            };
        }

        public async Task HoldAll()
        {
            var count = Pool.IdleConnections;
            for (var i = 0; i < count; i++)
                _held.Add(await Pool.GetConnectionLockAsync(SemaphorePriority.High));
            Assert.Equal(0, Pool.IdleConnections);
        }

        public void ReleaseHeld()
        {
            foreach (var connection in _held) connection.Dispose();
            _held.Clear();
        }

        public async ValueTask DisposeAsync()
        {
            Transport.Release();
            ReleaseHeld();
            Provider.Dispose();
            await Pool.DisposeAsync();
        }
    }

    private sealed class ControlledBodyClient : NntpClient
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _bodyCalls;
        public int BodyCalls => Volatile.Read(ref _bodyCalls);
        public bool ArticleFound { get; set; } = true;
        public Channel<string> Started { get; } = Channel.CreateUnbounded<string>();
        public void Release() => _release.TrySetResult();

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken ct) =>
            DecodedBodyAsync(segmentId, null, ct);

        public override async Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId,
            Action<ArticleBodyResult>? callback, CancellationToken ct)
        {
            Interlocked.Increment(ref _bodyCalls);
            Started.Writer.TryWrite(segmentId.ToString());
            await _release.Task.WaitAsync(ct);
            if (!ArticleFound)
            {
                callback?.Invoke(ArticleBodyResult.NotRetrieved);
                throw new UsenetArticleNotFoundException(segmentId);
            }
            callback?.Invoke(ArticleBodyResult.Retrieved);
            return new UsenetDecodedBodyResponse
            {
                SegmentId = segmentId, ResponseCode = 222, ResponseMessage = "body follows",
                Stream = new YencStream(new MemoryStream(Encoding.ASCII.GetBytes(
                    "=ybegin line=128 size=3 name=test.bin\r\nklm\r\n=yend size=3\r\n"))),
            };
        }

        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken ct) =>
            DecodedArticleAsync(segmentId, null, ct);

        public override async Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId,
            Action<ArticleBodyResult>? callback, CancellationToken ct)
        {
            var body = await DecodedBodyAsync(segmentId, callback, ct);
            return new UsenetDecodedArticleResponse
            {
                SegmentId = segmentId, ResponseCode = 220, ResponseMessage = "article follows",
                Stream = body.Stream, ArticleHeaders = new UsenetArticleHeader { Headers = [] },
            };
        }

        public override async IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
            IReadOnlyList<string> ids, int depth, [EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var id in ids)
            {
                var response = await DecodedBodyAsync(id, ct);
                yield return new PipelinedBodyResult { SegmentId = id, Found = true, Stream = response.Stream };
            }
        }

        public override async IAsyncEnumerable<PipelinedArticleResult> DecodedArticlesPipelinedAsync(
            IReadOnlyList<string> ids, int depth, [EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var id in ids)
            {
                var response = await DecodedArticleAsync(id, ct);
                yield return new PipelinedArticleResult
                {
                    SegmentId = id, Found = true, Stream = response.Stream, ArticleHeaders = response.ArticleHeaders,
                };
            }
        }

        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken ct) => Task.CompletedTask;
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken ct) => throw new NotSupportedException();
        public override void Dispose() { }
    }
}
