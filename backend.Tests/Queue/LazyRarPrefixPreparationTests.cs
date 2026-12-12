using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Config;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using NzbWebDAV.Tests.Services;
using UsenetSharp.Models;
using FileInfo = NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos.GetFileInfosStep.FileInfo;

namespace NzbWebDAV.Tests.Queue;

public class LazyRarPrefixPreparationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyEncryptedMissingInteriorsStartBeforeFinalVolumeRepair(bool encrypted)
    {
        var fixture = new RarPrefixFixture(true);
        byte[] Volume(int ordinal) => fixture.Volume(4096, 16384, ordinal == 0, ordinal == 3,
            encrypted, encrypted, volumeNumber: ordinal);
        var first = Volume(0);
        var last = Volume(3);
        var files = new List<FileInfo>
        {
            File("release.part001.rar", "first", first, first.Length + 4096),
            File("release.part002.rar", "retained", Volume(1), 4200),
            File("release.part003.rar", "deferred", null, 4200),
            File("release.part004.rar", "last", last, 100)
        };
        using var client = new ProbeClient(last.Length + 4096);
        DeferredRarPrefixWarmup? warmup = null;
        var processor = new LazyRarProcessor(files, client, new ConfigManager(),
            encrypted ? RarPrefixFixture.Password : null, default,
            files.Select(f => f.NzbFile).ToArray())
        {
            OnEncryptedContinuations = ids =>
            {
                Assert.Empty(client.HeaderReads);
                warmup = DeferredRarPrefixWarmup.TryStart(ids, Task.CompletedTask,
                    (_, _) => Task.FromResult<byte[]?>(Volume(2)), 8, default, Guid.NewGuid());
            }
        };
        try
        {
            var result = Assert.IsType<LazyRarProcessor.Result>(await processor.ProcessAsync());
            Assert.Equal(new[] { "last" }, client.HeaderReads);
            Assert.Null(result.UniformCompleteFileParts);
            if (!encrypted)
            {
                Assert.Null(warmup);
                return;
            }
            Assert.NotNull(warmup);
            await warmup.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            var fetched = Assert.Single(warmup.TakeCompleted());
            Assert.Equal("deferred", fetched.Key);
            Assert.Equal(Volume(2), fetched.Value);
        }
        finally { warmup?.Dispose(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RetainedHeadersAvoidProviderReadsAndMatchFallbackMetadata(bool rar5, bool encrypted)
    {
        var fixture = new RarPrefixFixture(rar5);
        var prefix = fixture.Volume(4096, 8192, first: true, last: false,
            encryptedPayload: encrypted, encryptedHeaders: encrypted);
        var volume = new byte[prefix.Length + 4096];
        prefix.CopyTo(volume, 0);
        var files = Files(prefix, volume.Length, rar5: rar5, encrypted: encrypted);
        using var cachedClient = new CachedRarImportTests.VolumeClient(new() { ["first"] = volume });
        var cached = await Process(files, cachedClient, encrypted);
        Assert.Empty(cachedClient.BodyReads);
        Assert.Equal(0, cachedClient.HeaderCalls);

        // Cover both clean EOF before a file header and a partially present
        // final header/cipher block, as well as missing and malformed prefixes.
        foreach (var retained in new byte[]?[] { null, [], prefix[..8], prefix[..^1], [1, 2, 3, 4] })
        {
            using var client = new CachedRarImportTests.VolumeClient(new() { ["first"] = volume });
            var fallbackFiles = new List<FileInfo> { files[0] with { First16KB = retained }, files[1] };
            var fallback = await Process(fallbackFiles, client, encrypted);
            Assert.Equal(new[] { "first" }, client.BodyReads);
            Assert.Equal(0, client.HeaderCalls);
            AssertSameMetadata(cached, fallback);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDoesNotOpenProviderFallback(bool encrypted)
    {
        var prefix = new RarPrefixFixture(true).Volume(4096, 8192, true, false,
            encryptedPayload: encrypted, encryptedHeaders: encrypted);
        using var client = new ProbeClient(prefix.Length + 4096);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new LazyRarProcessor(Files(prefix, prefix.Length + 4096), client, new ConfigManager(),
                encrypted ? RarPrefixFixture.Password : null, cancellation.Token).ProcessAsync());
        Assert.Equal(0, client.StreamOpens);
        Assert.Empty(client.HeaderReads);
    }

    [Fact]
    public async Task RetainedHeaderStillDiscoversUnknownVolumeSize()
    {
        var prefix = new RarPrefixFixture(true).Volume(4096, 8192, true, false);
        var volumeSize = prefix.Length + 4096;
        using var client = new ProbeClient(volumeSize);
        var files = Files(prefix, volumeSize);
        files[0] = files[0] with { FileSize = null };
        var result = await Process(files, client, false);
        Assert.Equal(1, client.SizeReads);
        Assert.Equal(0, client.StreamOpens);
        Assert.Empty(client.HeaderReads);
        Assert.Equal(volumeSize, result.FirstPart.SegmentIdByteRange.EndExclusive);
    }

    [Fact]
    public async Task RetainedHeaderStillRepairsUnderestimatedVolumeBounds()
    {
        var prefix = new RarPrefixFixture(true).Volume(4096, 8192, true, false);
        var volumeSize = prefix.Length + 4096;
        using var client = new ProbeClient(volumeSize);
        var result = await Process(Files(prefix, 100), client, false);
        Assert.Equal(0, client.StreamOpens);
        Assert.Equal(new[] { "first" }, client.HeaderReads);
        Assert.Equal(volumeSize, result.FirstPart.SegmentIdByteRange.EndExclusive);
        Assert.Equal(volumeSize, result.FirstPart.FilePartByteRange.EndExclusive);
        Assert.Equal(4096, result.FirstPart.FilePartByteRange.Count);
    }

    [Fact]
    public async Task RetainedHeaderSupportsPayloadSeekBeyondTwoGiB()
    {
        var prefix = new RarPrefixFixture(true).Volume(int.MaxValue, 2L * int.MaxValue, true, false);
        using var client = new ProbeClient(prefix.LongLength + int.MaxValue);
        var result = await Process(Files(prefix, prefix.LongLength + int.MaxValue, packed: int.MaxValue), client, false);
        Assert.Equal(0, client.StreamOpens);
        Assert.Empty(client.HeaderReads);
        Assert.Equal(int.MaxValue, result.FirstPart.FilePartByteRange.Count);
        Assert.True(result.FirstPart.FilePartByteRange.EndExclusive > int.MaxValue);
    }

    private static async Task<LazyRarProcessor.Result> Process(List<FileInfo> files, INntpClient client, bool encrypted) =>
        Assert.IsType<LazyRarProcessor.Result>(await new LazyRarProcessor(files, client, new ConfigManager(),
            encrypted ? RarPrefixFixture.Password : null, CancellationToken.None).ProcessAsync());

    private static List<FileInfo> Files(byte[] prefix, long firstSize, bool rar5 = true,
        bool encrypted = false, long packed = 4096)
    {
        var last = new RarPrefixFixture(rar5).Volume(packed, packed * 2, first: false, last: true,
            encryptedPayload: encrypted, encryptedHeaders: encrypted);
        return
        [
            File("release.part001.rar", "first", prefix, firstSize),
            File("release.part002.rar", "last", last, last.Length + packed),
        ];
    }

    private static FileInfo File(string name, string id, byte[]? prefix, long size) => new()
    {
        FileName = name, First16KB = prefix, FileSize = size, IsRar = true,
        ReleaseDate = DateTimeOffset.UnixEpoch,
        NzbFile = new NzbFile
        {
            Subject = name, Segments = { new NzbSegment { MessageId = id, Bytes = size } },
        },
    };

    private static void AssertSameMetadata(LazyRarProcessor.Result expected, LazyRarProcessor.Result actual)
    {
        Assert.Equal(expected.PathInArchive, actual.PathInArchive);
        Assert.Equal(expected.TotalFileSize, actual.TotalFileSize);
        Assert.Equal(expected.Password, actual.Password);
        Assert.Equal(expected.ArchiveName, actual.ArchiveName);
        Assert.Equal(expected.ReleaseDate, actual.ReleaseDate);
        Assert.Equal(expected.FirstPart.SegmentIds, actual.FirstPart.SegmentIds);
        Assert.Equal(expected.FirstPart.SegmentIdByteRange.StartInclusive, actual.FirstPart.SegmentIdByteRange.StartInclusive);
        Assert.Equal(expected.FirstPart.SegmentIdByteRange.EndExclusive, actual.FirstPart.SegmentIdByteRange.EndExclusive);
        Assert.Equal(expected.FirstPart.FilePartByteRange.StartInclusive, actual.FirstPart.FilePartByteRange.StartInclusive);
        Assert.Equal(expected.FirstPart.FilePartByteRange.EndExclusive, actual.FirstPart.FilePartByteRange.EndExclusive);
        Assert.Equal(expected.AesParams?.Key, actual.AesParams?.Key);
        Assert.Equal(expected.AesParams?.Iv, actual.AesParams?.Iv);
        Assert.Equal(expected.AesParams?.DecodedSize, actual.AesParams?.DecodedSize);
        Assert.Empty(actual.PendingParts);
        var last = actual.UniformCompleteFileParts![1];
        var expectedLast = expected.UniformCompleteFileParts![1];
        Assert.Equal(expectedLast.SegmentIds, last.SegmentIds);
        Assert.Equal(expectedLast.SegmentIdByteRange, last.SegmentIdByteRange);
        Assert.Equal(expectedLast.FilePartByteRange, last.FilePartByteRange);
        Assert.Equal(expected.FirstHeaderFingerprint, actual.FirstHeaderFingerprint);
    }

    private sealed class ProbeClient(long actualSize) : NntpClient
    {
        public int StreamOpens { get; private set; }
        public int SizeReads { get; private set; }
        public List<string> HeaderReads { get; } = [];
        public override Task<long> GetFileSizeAsync(NzbFile file, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            SizeReads++;
            return Task.FromResult(actualSize);
        }
        public override NzbFileStream GetFileStream(NzbFile file, long fileSize, long readAheadBytes)
        {
            StreamOpens++;
            throw new InvalidOperationException("Retained headers should avoid opening the provider stream.");
        }
        public override Task<UsenetYencHeader> GetYencHeadersAsync(string segmentId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            HeaderReads.Add(segmentId);
            return Task.FromResult(new UsenetYencHeader
            {
                FileName = "volume.rar", FileSize = actualSize, PartOffset = 0, PartSize = actualSize,
                PartNumber = 1, TotalParts = 1, LineLength = 128,
            });
        }
        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public override void Dispose() { }
    }
}
