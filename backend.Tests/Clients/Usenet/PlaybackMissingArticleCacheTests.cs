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
/// A player retrying a seek next to a hole asks for the same missing article
/// again and again. Once every provider has said it is missing, playback
/// should not ask them all again for a while.
/// </summary>
public class PlaybackMissingArticleCacheTests
{
    [Fact]
    public async Task PlaybackDoesNotAskProvidersAgainForAnArticleMissingEverywhere()
    {
        await using var primary = Fixture.Create("primary");
        await using var backup = Fixture.Create("backup", ProviderType.BackupOnly);
        using var client = Client(primary, backup);

        await AssertMissing(client, PlaybackToken);
        await AssertMissing(client, PlaybackToken);

        Assert.Equal(1, primary.Transport.BodyCalls);
        Assert.Equal(1, backup.Transport.BodyCalls);
    }

    [Fact]
    public async Task MissVerdictThatSkippedATrippedProviderIsNotReused()
    {
        await using var primary = Fixture.Create("primary");
        await using var backup = Fixture.Create("backup", ProviderType.BackupOnly);
        backup.Breaker.RecordFailure();
        backup.Breaker.RecordFailure();
        backup.Breaker.RecordFailure();
        using var client = Client(primary, backup);

        await AssertMissing(client, PlaybackToken);
        await AssertMissing(client, PlaybackToken);

        Assert.Equal(2, primary.Transport.BodyCalls);
        Assert.Equal(0, backup.Transport.BodyCalls);
    }

    [Fact]
    public async Task NonPlaybackLookupsStillAskProviders()
    {
        await using var primary = Fixture.Create("primary");
        await using var backup = Fixture.Create("backup", ProviderType.BackupOnly);
        using var client = Client(primary, backup);

        await AssertMissing(client, PlaybackToken);
        await AssertMissing(client, () => ContextualCancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None));

        Assert.Equal(2, primary.Transport.BodyCalls);
    }

    [Fact]
    public void CachedMissExpires()
    {
        var now = 0L;
        var cache = new MissingArticleCache(TimeSpan.FromSeconds(10), capacity: 16, () => now);
        cache.Add("segment");
        Assert.True(cache.Contains("segment"));

        now = (long)TimeSpan.FromSeconds(11).TotalMilliseconds;

        Assert.False(cache.Contains("segment"));
    }

    [Fact]
    public void FullCacheStillAcceptsNewMisses()
    {
        var cache = new MissingArticleCache(TimeSpan.FromMinutes(1), capacity: 2, () => 0);
        cache.Add("a");
        cache.Add("b");
        cache.Add("c");

        Assert.True(cache.Contains("c"));
    }

    private static async Task AssertMissing(
        MultiProviderNntpClient client, Func<ContextualCancellationTokenSource> token)
    {
        using var source = token();
        await Assert.ThrowsAsync<UsenetArticleNotFoundException>(
            () => client.DecodedBodyAsync("segment", source.Token).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static ContextualCancellationTokenSource PlaybackToken()
    {
        var source = ContextualCancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        source.SetContext(new DownloadPriorityContext { Priority = SemaphorePriority.High });
        return source;
    }

    private static MultiProviderNntpClient Client(params Fixture[] fixtures) => new(
        fixtures.Select(f => f.Provider).ToList(), new ProviderUsageTracker(),
        providerAttemptTimeout: TimeSpan.FromSeconds(2), providerOperationTimeout: TimeSpan.FromSeconds(4));

    private sealed class Fixture : IAsyncDisposable
    {
        public required ConnectionPool<INntpClient> Pool { get; init; }
        public required MultiConnectionNntpClient Provider { get; init; }
        public required ProviderCircuitBreaker Breaker { get; init; }
        public required MissingClient Transport { get; init; }

        public static Fixture Create(string host, ProviderType type = ProviderType.Pooled)
        {
            var transport = new MissingClient();
            var breaker = new ProviderCircuitBreaker(host);
            var pool = new ConnectionPool<INntpClient>(1, _ => ValueTask.FromResult<INntpClient>(transport));
            return new Fixture
            {
                Pool = pool, Breaker = breaker, Transport = transport,
                Provider = new MultiConnectionNntpClient(pool, type, breaker, host,
                    byteLimit: null, bytesUsedOffset: 0, priority: 0, prepOnly: false, prepSpreadEnabled: false),
            };
        }

        public async ValueTask DisposeAsync()
        {
            Provider.Dispose();
            await Pool.DisposeAsync();
        }
    }

    private sealed class MissingClient : NntpClient
    {
        private int _bodyCalls;
        public int BodyCalls => Volatile.Read(ref _bodyCalls);

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken ct) =>
            DecodedBodyAsync(segmentId, null, ct);

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken ct)
        {
            Interlocked.Increment(ref _bodyCalls);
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
