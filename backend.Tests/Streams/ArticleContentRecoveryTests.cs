using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Streams;

public class ArticleContentRecoveryTests
{
    private const int Size = 40_000_000;
    private static readonly string[] Ids = Enumerable.Range(1, 53).Select(n => $"volume-{n}").ToArray();

    [Theory]
    [InlineData(118, 119)]
    [InlineData(126, 230)]
    public async Task ConflictingProvidersAreSkippedOnlyForTheAffectedVolume(int offset, int part)
    {
        var primary = new Source(part);
        var backup = new Source(part);
        var good = new Source(1);
        using var client = new MultiProviderNntpClient([
            Provider(primary, ProviderType.Pooled, "primary"),
            Provider(backup, ProviderType.BackupAndStats, "backup"),
            Provider(good, ProviderType.BackupOnly, "good")], new ProviderUsageTracker());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var context = CancellationTokenContext.SetContext(timeout.Token,
            new DownloadPriorityContext { Priority = SemaphorePriority.High });
        async Task Read()
        {
            await using var stream = new NzbFileStream(Ids, Size, client, 0) { Position = offset };
            stream.SetReadBudget(32);
            var bytes = new byte[32];
            await stream.ReadExactlyAsync(bytes, timeout.Token);
            Assert.Equal(Enumerable.Range(offset, 32).Select(i => (byte)i), bytes);
        }
        await Read();
        var attempts = primary.Calls;
        Assert.True(attempts > 0);
        Assert.Equal(1, backup.Calls);
        await Read();
        Assert.Equal(attempts, primary.Calls);
        Assert.Equal(1, backup.Calls);
        Assert.Equal(2, good.Calls);
        Assert.False(ArticleContentRecovery.HasConflict(client, Ids[0], Size + 1, 53));
        Assert.False(ArticleContentRecovery.HasConflict(client, Ids[1], Size, 53));
        Assert.Null(MultiProviderNntpClient.AttributionContext.Value);
    }

    [Fact]
    public async Task StaleHotCacheAndTruncatedProviderCannotMaskAValidBackup()
    {
        var shortPart = new Source(1) { Truncate = true };
        var good = new Source(1);
        using var client = new HotSegmentCacheNntpClient(new MultiProviderNntpClient([
            Provider(shortPart, ProviderType.Pooled, "short"),
            Provider(good, ProviderType.BackupOnly, "good")], new ProviderUsageTracker()));
        client.Seed(Ids[0], new UsenetYencHeader
        {
            FileName = "collision", FileSize = 80_988_160, PartOffset = 76_909_568,
            PartSize = 128, PartNumber = 230, TotalParts = 280, LineLength = 128
        }, new byte[128]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var context = CancellationTokenContext.SetContext(timeout.Token,
            new DownloadPriorityContext { Priority = SemaphorePriority.High });
        await using var stream = new NzbFileStream(Ids, Size, client, 0) { Position = 126 };
        stream.SetReadBudget(4);
        var bytes = new byte[4];
        await stream.ReadExactlyAsync(bytes, timeout.Token);
        Assert.Equal(new byte[] { 126, 127, 128, 129 }, bytes);
        Assert.Equal(1, shortPart.Calls);
        Assert.Equal(1, good.Calls);
    }

    [Fact]
    public async Task ConflictsNeverReturnWrongBytesOrAMissingVerdictAndCanBeRechecked()
    {
        var primary = new Source(119);
        using var client = new MultiProviderNntpClient([Provider(primary, ProviderType.Pooled, "only")],
            new ProviderUsageTracker());
        await using var stream = new NzbFileStream(Ids, Size, client, 0) { Position = 118 };
        await Assert.ThrowsAsync<ArticleContentMismatchException>(() => stream.ReadAsync(new byte[10]).AsTask());
        Assert.Equal(118, stream.Position);
        primary.Part = 1;
        await ArticleContentRecovery.VerifyAsync(client, Ids[0], Size, 53, default);
        Assert.False(ArticleContentRecovery.HasConflict(client, Ids[0], Size, 53));
    }

    private static MultiConnectionNntpClient Provider(Source source, ProviderType type, string host) =>
        new(new ConnectionPool<INntpClient>(1, _ => ValueTask.FromResult<INntpClient>(source)),
            type, new ProviderCircuitBreaker(host), host, null, 0, 0, false, true);

    private sealed class Source(int part) : WrappingNntpClient(null!)
    {
        public int Part = part;
        public int Calls;
        public bool Truncate;
        public override void Dispose() { }
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId id,
            Action<ArticleBodyResult>? ready, CancellationToken ct)
        {
            Calls++;
            var header = new UsenetYencHeader
            {
                FileName = "volume.rar", FileSize = Part == 1 ? Size : 200_294_400,
                PartOffset = Part == 1 ? 0 : 40_690_688, PartSize = 768_000, PartNumber = Part,
                TotalParts = Part == 1 ? 53 : 500, LineLength = 128
            };
            var data = new byte[Truncate ? 512 : header.PartSize];
            if (Part == 1) for (var i = 0; i < data.Length; ++i) data[i] = (byte)i;
            ready?.Invoke(ArticleBodyResult.Retrieved);
            return Task.FromResult(new UsenetDecodedBodyResponse { SegmentId = id, ResponseCode = 222,
                ResponseMessage = "test", Stream = new CachedYencStream(header, new MemoryStream(data)) });
        }
    }
}
