using System.Text;
using MemoryPack;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using NzbWebDAV.Utils;
using SharpCompress.Common.Rar;
using SharpCompress.Common.Rar.Headers;

namespace NzbWebDAV.Tests.Services;

public class PlaybackEndpointsAndArchiveReliabilityTests
{
    [Fact]
    public async Task PlaybackTransferPump_PrematureEofCallsOnSourceErrorAndThrowsEndOfStream()
    {
        var diagnostics = new PlaybackRequestDiagnostics(
            Guid.NewGuid(), "/view/test.mkv", "test.mkv", "bytes=0-99");
        using var source = new MemoryStream(new byte[40]);
        using var dest = new MemoryStream();
        Exception? sourceError = null;
        long errorOffset = -1;

        var ex = await Assert.ThrowsAsync<EndOfStreamException>(() =>
            PlaybackTransferPump.CopyAsync(
                source,
                dest,
                diagnostics,
                startOffset: 0,
                endOffset: null,
                seekSource: false,
                onBytesServed: null,
                onSourceError: (e, pos) =>
                {
                    sourceError = e;
                    errorOffset = pos;
                },
                cancellationToken: CancellationToken.None,
                expectedLength: 100));

        Assert.Same(ex, sourceError);
        Assert.Equal(40, errorOffset);
    }

    [Fact]
    public void PlaybackReadAheadTracker_UpwardOscillationDuringStarvationDoesNotResetQualificationClock()
    {
        var time = new ManualTimeProvider();
        var tracker = new PlaybackReadAheadTracker(time);
        tracker.ProducerStarted(10_000_000);
        // Arm the minimum once read-ahead fills to target.
        tracker.SegmentBuffered(10_000_000);

        // Drain to 0 at t=0.
        tracker.SegmentDequeued(10_000_000);
        // Small upward blip at t=500ms (still severely starved).
        time.Advance(TimeSpan.FromMilliseconds(500));
        tracker.SegmentBuffered(750_000);
        // Another 600ms later (t=1100ms total below minimum): must qualify!
        time.Advance(TimeSpan.FromMilliseconds(600));
        tracker.SegmentDequeued(250_000);

        var snapshot = tracker.Complete();
        Assert.NotNull(snapshot.MinimumBytes);
        Assert.True(snapshot.MinimumBytes < 10_000_000);
    }

    [Fact]
    public void PlaybackRequestDiagnostics_UnreportedCompletedUpstreamWaitStillRecordsWaitWindow()
    {
        var stats = new PlaybackSessionStats();
        var sessionId = Guid.NewGuid();
        var diag = new PlaybackRequestDiagnostics(
            sessionId, "/view/movie.mkv", "movie.mkv", null, sessionStats: stats);

        diag.RecordTransfer(
            bytes: 65536,
            position: 65536,
            upstreamReadMs: 1500,
            downstreamWriteMs: 5,
            upstreamOnset: (0, 1),
            downstreamOnset: (0, 0),
            upstreamReportedMs: 0,
            downstreamReportedMs: 0);

        var snapshot = stats.Peek(sessionId);
        Assert.NotNull(snapshot);
        Assert.True(snapshot!.UpstreamWaitWallMs >= 1500);
        Assert.Single(snapshot.UpstreamWaitWindows);
    }

    [Fact]
    public async Task PlayResolutionCoalescer_LeaderAbortDoesNotCancelSharedWorkWhileFollowerWaits()
    {
        var coalescer = new PlayResolutionCoalescer();
        var leaderLease = coalescer.Acquire("movie:tt1234567");
        Assert.True(leaderLease.IsLeader);
        var followerLease = coalescer.Acquire("movie:tt1234567");
        Assert.False(followerLease.IsLeader);

        using var leaderCts = new CancellationTokenSource();
        using var followerCts = new CancellationTokenSource();
        using var leaderReg = leaderLease.AttachParticipant(leaderCts.Token);
        var followerWait = followerLease.WaitAsync(followerCts.Token);

        // Leader cancels (probe aborted) while follower is still waiting.
        leaderCts.Cancel();
        Assert.False(leaderLease.SharedCancellationToken.IsCancellationRequested);

        // Follower also cancels -> shared work now cancels.
        followerCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => followerWait);
        Assert.True(leaderLease.SharedCancellationToken.IsCancellationRequested);

        leaderLease.Publish(null);
    }

    [Fact]
    public async Task VariantResolver_SkipsBrokenNegativeCacheItemsAndProtectsActiveReads()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"variant-test-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        try
        {
            await using var ctx = new DavDatabaseContext(options);
            await ctx.Database.EnsureCreatedAsync();

            var brokenId = Guid.NewGuid();
            var healthyId = Guid.NewGuid();
            var groupKey = "movie:tt9999999";

            ctx.HistoryItems.AddRange(
                new HistoryItem
                {
                    Id = brokenId,
                    CreatedAt = DateTime.Now.AddHours(-3),
                    FileName = "broken.nzb",
                    JobName = "broken",
                    Category = "movies",
                    DownloadStatus = HistoryItem.DownloadStatusOption.Completed,
                    ContentGroupKey = groupKey,
                },
                new HistoryItem
                {
                    Id = healthyId,
                    CreatedAt = DateTime.Now.AddHours(-2),
                    FileName = "healthy.nzb",
                    JobName = "healthy",
                    Category = "movies",
                    DownloadStatus = HistoryItem.DownloadStatusOption.Completed,
                    ContentGroupKey = groupKey,
                });
            var brokenDavId = Guid.NewGuid();
            var healthyDavId = Guid.NewGuid();
            ctx.Items.AddRange(
                new DavItem
                {
                    Id = brokenDavId,
                    IdPrefix = brokenDavId.GetFiveLengthPrefix(),
                    Name = "broken.mkv",
                    Path = "/content/movies/broken/broken.mkv",
                    Type = DavItem.ItemType.UsenetFile,
                    FileSize = 10_000_000_000,
                    HistoryItemId = brokenId,
                    CreatedAt = DateTime.UtcNow,
                },
                new DavItem
                {
                    Id = healthyDavId,
                    IdPrefix = healthyDavId.GetFiveLengthPrefix(),
                    Name = "healthy.mkv",
                    Path = "/content/movies/healthy/healthy.mkv",
                    Type = DavItem.ItemType.UsenetFile,
                    FileSize = 10_000_000_000,
                    HistoryItemId = healthyId,
                    CreatedAt = DateTime.UtcNow,
                });
            await ctx.SaveChangesAsync();

            var config = new ConfigManager();
            config.UpdateValues([
                new ConfigItem { ConfigName = "variants.mode", ConfigValue = "smart" },
                new ConfigItem { ConfigName = "variants.max-per-group", ConfigValue = "1" },
                new ConfigItem { ConfigName = "variants.eviction-strategy", ConfigValue = "lru" },
                new ConfigItem { ConfigName = "variants.eviction-active-grace-seconds", ConfigValue = "60" },
            ]);
            var negativeCache = new CandidateNegativeCache(config);
            negativeCache.MarkHistoryItemBroken(brokenId);

            var activeReads = new ActiveReadRegistry();
            var sid = activeReads.GetOrCreate("/view/healthy", "client", "healthy.mkv", 10_000_000_000);
            activeReads.UpdateContentIds(sid, null, healthyId);
            activeReads.MarkRequestStarted(sid, "127.0.0.1", "TestPlayer");

            var resolver = new VariantResolver(config, negativeCache, activeReads);
            var entry = new NzbResolutionCache.Entry
            {
                Type = "movie",
                Id = "tt9999999",
                ProfileToken = "tok",
                StartIndex = 0,
                CreatedAt = DateTime.UtcNow,
                Candidates =
                [
                    new NzbResolutionCache.Candidate
                    {
                        IndexerName = "idx",
                        IndexerUserAgent = "ua",
                        NzbUrl = "http://example/1",
                        Title = "Movie",
                        Size = 10_000_000_000,
                    }
                ],
            };

            var decision = await resolver.ResolveAsync(ctx, entry, CancellationToken.None);
            Assert.NotNull(decision.ReuseMatch);
            Assert.Equal(healthyId, decision.ReuseMatch!.Row.HistoryItemId);

            // EnforceCapAsync with cap=1 should evict brokenId (unprotected), NOT healthyId (active read).
            var dbClient = new DavDatabaseClient(ctx);
            var evicted = await resolver.EnforceCapAsync(dbClient, null, groupKey, CancellationToken.None);
            Assert.Contains(brokenId, evicted);
            Assert.DoesNotContain(healthyId, evicted);
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task CachedRarHeaderParserAndLazyRarResolver_SupportTrailingVolumesOver2GiB()
    {
        const long over2GiB = 3L * 1024 * 1024 * 1024; // 3 GiB (> int.MaxValue)
        const long firstSize = 1024L;
        const long totalSize = firstSize + over2GiB;

        var fixture = new RarPrefixFixture(rar5: true);
        var vol0 = fixture.Volume(firstSize, totalSize, first: true, last: false);
        var vol1 = fixture.Volume(over2GiB, totalSize, first: false, last: true);

        await using var stream0 = new LongSeekablePrefixStream(vol0);
        var headers0 = await RarUtil.ReadHeadersUntilFirstFileAsync(stream0, null, CancellationToken.None);
        var file0 = headers0.Last(h => h.HeaderType == HeaderType.File);

        var source = new LazyRarProcessor.Result
        {
            ArchiveName = "big4k",
            PathInArchive = "movie.mkv",
            Password = null,
            AesParams = null,
            TotalFileSize = totalSize,
            ReleaseDate = DateTimeOffset.UnixEpoch,
            FirstHeaderFingerprint = CachedRarHeaderParser.CaptureFingerprint(file0),
            FirstPart = new DavMultipartFile.FilePart
            {
                SegmentIds = ["s0"],
                SegmentIdByteRange = new LongRange(0, vol0.Length + firstSize + 16),
                FilePartByteRange = LongRange.FromStartAndSize(file0.GetDataStartPosition(), firstSize),
            },
            PendingParts =
            [
                new DavMultipartFile.PendingPart
                {
                    SegmentIds = ["s1"],
                    HeaderPrefix = vol1,
                    SegmentIdByteRange = new LongRange(0, vol1.Length + over2GiB + 16),
                    EstimatedDataSize = over2GiB,
                }
            ],
        };

        var outcome = await CachedRarHeaderParser.BuildCompleteMapAsync(source, CancellationToken.None);
        Assert.Equal(CachedRarHeaderParser.SkipReason.None, outcome.Reason);
        Assert.NotNull(outcome.FileParts);
        Assert.Equal(2, outcome.FileParts!.Length);
        Assert.Equal(over2GiB, outcome.FileParts[1].FilePartByteRange.Count);

        var mpf = new DavMultipartFile
        {
            Id = Guid.NewGuid(),
            Metadata = new DavMultipartFile.Meta
            {
                PathInArchive = source.PathInArchive,
                FileParts = [source.FirstPart],
                PendingParts = source.PendingParts,
                IsLazy = true,
            },
        };
        using var resolver = new LazyRarResolver(null!, null!);
        var resolved = await resolver.DoResolveAsync(
            mpf, mpf.Metadata.PendingParts[0], null, null, CancellationToken.None);
        Assert.Equal(over2GiB, resolved.FilePartByteRange.Count);
    }

    [Fact]
    public async Task CachedRarHeaderEvidenceCache_SurvivesPartialCommitOfLeadingVolumes()
    {
        var fixture = new RarPrefixFixture(rar5: true);
        var vol0 = fixture.Volume(37, 110, true, false, encryptedPayload: true, encryptedHeaders: true);
        var vol1 = fixture.Volume(41, 110, false, false, encryptedPayload: true, encryptedHeaders: true);
        var vol2 = fixture.Volume(34, 110, false, true, encryptedPayload: true, encryptedHeaders: true, volumeNumber: 2);

        await using var s0 = new LongSeekablePrefixStream(vol0);
        var headers0 = await RarUtil.ReadHeadersUntilFirstFileAsync(s0, RarPrefixFixture.Password, CancellationToken.None);
        var file0 = headers0.Last(h => h.HeaderType == HeaderType.File);

        var source = new LazyRarProcessor.Result
        {
            ArchiveName = "enc",
            PathInArchive = "movie.mkv",
            Password = RarPrefixFixture.Password,
            TotalFileSize = 110,
            AesParams = fixture.Aes(110),
            ReleaseDate = DateTimeOffset.UnixEpoch,
            FirstHeaderFingerprint = CachedRarHeaderParser.CaptureFingerprint(file0),
            FirstPart = new DavMultipartFile.FilePart
            {
                SegmentIds = ["v0"],
                SegmentIdByteRange = new LongRange(0, vol0.Length + 37 + 2),
                FilePartByteRange = LongRange.FromStartAndSize(file0.GetDataStartPosition(), 37),
            },
            PendingParts =
            [
                new DavMultipartFile.PendingPart
                {
                    SegmentIds = ["v1"], HeaderPrefix = vol1,
                    SegmentIdByteRange = new LongRange(0, vol1.Length + 41 + 2), EstimatedDataSize = 41,
                },
                new DavMultipartFile.PendingPart
                {
                    SegmentIds = ["v2"], HeaderPrefix = vol2,
                    SegmentIdByteRange = new LongRange(0, vol2.Length + 34 + 2), EstimatedDataSize = 34,
                },
            ],
        };

        using var cache = new CachedRarHeaderEvidenceCache();
        var completed = await CachedRarHeaderParser.BuildCompleteMapAsync(source, CancellationToken.None, cache);
        Assert.NotNull(completed.FileParts);

        // Simulate partial commit where volume 1 has been moved into FileParts and volume 2 remains pending.
        var partialMeta = new DavMultipartFile.Meta
        {
            AesParams = source.AesParams,
            ArchivePassword = source.Password,
            PathInArchive = source.PathInArchive,
            FileParts = [source.FirstPart, completed.FileParts![1]],
            PendingParts = [source.PendingParts[1]],
            IsLazy = true,
        };

        var scope = cache.ForArchive(partialMeta);
        Assert.NotNull(scope);
        Assert.True(scope!.TryGet(partialMeta.PendingParts[0], out var hit));
        Assert.Equal(34, hit.FilePartByteRange.Count);
    }

    [Fact]
    public async Task LazyRarProcessor_RejectsMixedArchivesVolumeGapsAndOverflowingSuffixes()
    {
        static GetFileInfosStep.FileInfo MakeFileInfo(string name)
        {
            var nzbFile = new NzbFile { Subject = name };
            nzbFile.Segments.Add(new NzbSegment { MessageId = name, Bytes = 1000 });
            return new GetFileInfosStep.FileInfo
            {
                NzbFile = nzbFile,
                FileName = name,
                FileSize = 1000,
                ReleaseDate = DateTimeOffset.UnixEpoch,
                IsRar = true,
            };
        }

        // Mixed archive basenames (Movie + Sample) must fall back to eager (return null).
        var mixed = new LazyRarProcessor(
            [MakeFileInfo("Movie.part01.rar"), MakeFileInfo("Sample.part02.rar")],
            null!, new ConfigManager(), null, CancellationToken.None);
        Assert.Null(await mixed.ProcessAsync());

        // Missing volume gap (part01 + part03) must fall back to eager (return null).
        var gapped = new LazyRarProcessor(
            [MakeFileInfo("Movie.part01.rar"), MakeFileInfo("Movie.part03.rar")],
            null!, new ConfigManager(), null, CancellationToken.None);
        Assert.Null(await gapped.ProcessAsync());

        // Huge numeric suffix must NOT throw OverflowException.
        var overflow = new LazyRarProcessor(
            [MakeFileInfo("Movie.part99999999999999999999.rar")],
            null!, new ConfigManager(), null, CancellationToken.None);
        Assert.Null(await overflow.ProcessAsync());
    }

    [Fact]
    public async Task RarUtil_SkipsRar5CommentServiceHeaderBeforeFirstFile()
    {
        var fixture = new RarPrefixFixture(rar5: true);
        var baseVolume = fixture.Volume(64, 64, first: true, last: true);
        // Split baseVolume into [signature(8) + archiveHeader] and [fileHeader],
        // and inject a RAR5 CMT service header with a 12-byte comment payload between them.
        var commentBytes = Encoding.ASCII.GetBytes("HelloComment");
        var cmtHeader = BuildRar5ServiceCmtHeader(commentBytes);

        // Locate where the archive header ends (signature is 8 bytes; archive header is 4-byte crc + vint size + content).
        var archiveHeaderSize = 4 + 1 + baseVolume[8 + 4];
        var splitOffset = 8 + archiveHeaderSize;
        byte[] volumeWithCmt =
        [
            ..baseVolume[..splitOffset],
            ..cmtHeader,
            ..commentBytes,
            ..baseVolume[splitOffset..],
        ];

        await using var s1 = new LongSeekablePrefixStream(volumeWithCmt);
        var headers = await RarUtil.ReadHeadersUntilFirstFileAsync(s1, null, CancellationToken.None);
        var fileHeader = headers.FirstOrDefault(h => h.HeaderType == HeaderType.File);
        Assert.NotNull(fileHeader);
        Assert.Equal("movie.mkv", fileHeader!.GetFileName());

        await using var s2 = new LongSeekablePrefixStream(volumeWithCmt);
        var found = await RarUtil.FindFirstFileHeaderAsync(s2, null, h => h.GetFileName() == "movie.mkv", CancellationToken.None);
        Assert.NotNull(found);
        Assert.Equal("movie.mkv", found!.GetFileName());
    }

    private static byte[] BuildRar5ServiceCmtHeader(byte[] commentPayload)
    {
        // RAR5 Service Header (type = 3): flags = 0x0002 (has data area), dataSize = commentPayload.Length,
        // fileFlags = 0, unpackedSize = commentPayload.Length, attrs = 0, compInfo = 0 (m0), hostOS = 1, name = "CMT".
        var name = Encoding.ASCII.GetBytes("CMT");
        var content = new List<byte> { 3, 2 }; // type=3 (service), flags=2 (data area present)
        content.Add((byte)commentPayload.Length); // data size vint
        content.Add(0); // file flags
        content.Add((byte)commentPayload.Length); // unpacked size
        content.AddRange([0, 0, 1]); // attrs, m0, Unix
        content.Add((byte)name.Length);
        content.AddRange(name);

        byte[] sized = [(byte)content.Count, ..content];
        uint crc = 0xFFFFFFFFu;
        foreach (var b in sized)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        crc = ~crc;
        return [..BitConverter.GetBytes(crc), ..sized];
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }
}
