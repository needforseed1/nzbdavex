using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Queue.NestedRarExpansion;
using NzbWebDAV.Streams;
using NzbWebDAV.Tests.Services;

namespace NzbWebDAV.Tests.Queue;

public class NestedRarStreamingTests
{
    [Fact]
    public void RangeMapperSplitsInnerRangeAcrossOuterFragmentBoundaryExactly()
    {
        var nzb1 = MakeNzb("outer-1", 200);
        var nzb2 = MakeNzb("outer-2", 250);

        // Two outer fragments of 100 bytes each -> virtual [0,100) and [100,200).
        // Outer payloads start at offset 40 in outer-1 and offset 75 in outer-2.
        var fragments = NestedRarRangeMapper.BuildOuterFragments(
        [
            MakeOuterSegment(nzb1, 200, "outer", 0, "episode.rar", 40, 100, 200, false, true),
            MakeOuterSegment(nzb2, 250, "outer", 1, "episode.rar", 75, 100, 200, true, false),
        ]);

        // Plan example: inner payload [90, 120) contributes 10 bytes from fragment 0 and 20 from fragment 1.
        var mapped = NestedRarRangeMapper.MapInnerRangeToOuterFileParts(fragments, new LongRange(90, 120));

        Assert.Equal(2, mapped.Count);

        Assert.Equal(["outer-1-0"], mapped[0].SegmentIds);
        Assert.Equal(new LongRange(0, 200), mapped[0].SegmentIdByteRange);
        Assert.Equal(new LongRange(130, 140), mapped[0].FilePartByteRange);

        Assert.Equal(["outer-2-0"], mapped[1].SegmentIds);
        Assert.Equal(new LongRange(0, 250), mapped[1].SegmentIdByteRange);
        Assert.Equal(new LongRange(75, 95), mapped[1].FilePartByteRange);
    }

    [Fact]
    public void RangeMapperRejectsOutOfBoundsInnerRange()
    {
        var nzb1 = MakeNzb("outer-1", 120);
        var fragments = NestedRarRangeMapper.BuildOuterFragments(
        [
            MakeOuterSegment(nzb1, 120, "outer", 0, "episode.rar", 20, 100, 100, false, false),
        ]);

        Assert.Throws<InvalidDataException>(() =>
            NestedRarRangeMapper.MapInnerRangeToOuterFileParts(fragments, new LongRange(50, 101)));
    }

    [Fact]
    public async Task VirtualInnerVolumeStreamBuffersSmallSequentialHeaderReadsAcrossFragments()
    {
        var part1 = SyntheticRarArchiveBuilder.CreateDeterministicBytes(300, seed: 11);
        var part2 = SyntheticRarArchiveBuilder.CreateDeterministicBytes(400, seed: 22);
        var outer1 = new byte[50 + part1.Length + 20];
        var outer2 = new byte[30 + part2.Length + 10];
        part1.CopyTo(outer1, 50);
        part2.CopyTo(outer2, 30);

        using var client = new SyntheticNntpClient();
        var nzb1 = client.AddFile("outer.part01.rar", outer1, maxSegmentSize: 1024, idPrefix: "vbuf-1");
        var nzb2 = client.AddFile("outer.part02.rar", outer2, maxSegmentSize: 1024, idPrefix: "vbuf-2");

        var fragments = NestedRarRangeMapper.BuildOuterFragments(
        [
            MakeOuterSegment(nzb1, outer1.Length, "outer", 0, "inner.rar", 50, part1.Length, part1.Length + part2.Length, false, true),
            MakeOuterSegment(nzb2, outer2.Length, "outer", 1, "inner.rar", 30, part2.Length, part1.Length + part2.Length, true, false),
        ]);

        var expected = part1.Concat(part2).ToArray();
        await using var stream = new VirtualInnerVolumeStream(fragments, client);

        // Simulate SharpCompress doing many tiny 1-byte and 4-byte sequential reads across the join.
        var actual = new byte[expected.Length];
        var pos = 0;
        while (pos < actual.Length)
        {
            var chunkSize = pos % 2 == 0 ? 1 : 4;
            var toRead = Math.Min(chunkSize, actual.Length - pos);
            var read = await stream.ReadAsync(actual.AsMemory(pos, toRead));
            Assert.True(read > 0);
            pos += read;
        }

        Assert.Equal(expected, actual);
        // Only one body fetch per outer fragment (buffered in memory, not re-opened per tiny read).
        Assert.Equal(2, client.BodyReads.Count);

        // Backward seek into fragment 0 returns exact bytes.
        stream.Seek(295, SeekOrigin.Begin);
        var acrossJoin = new byte[12];
        await stream.ReadExactlyAsync(acrossJoin);
        Assert.Equal(expected[295..307], acrossJoin);
    }

    [Theory]
    [InlineData(false, false)] // RAR4, eager
    [InlineData(false, true)]  // RAR4, lazy enabled (must bail out to eager)
    [InlineData(true, false)]  // RAR5, eager
    [InlineData(true, true)]   // RAR5, lazy enabled (must bail out to eager)
    public async Task NestedClassicMultipartSplitAcrossOuterVolumesAndArticleBoundariesStreamsExactBytes(
        bool rar5,
        bool lazyParsing)
    {
        // Deterministic video payload spanning episode.rar (inner vol 0) and episode.r00 (inner vol 1).
        var videoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(18_500, seed: rar5 ? 105 : 104);
        const int innerSplitPoint = 10_200;

        var innerVolumes = SyntheticRarArchiveBuilder.BuildMultiVolume(
            ["episode.rar", "episode.r00"],
            rar5: rar5,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("Nocturne.S01E02.mkv", videoBytes)],
            payloadLimitsPerVolume: [innerSplitPoint]);

        // Wrap both inner volumes into a 3-volume outer RAR archive so:
        // - episode.rar is split across outer.part01.rar and outer.part02.rar (outer-fragment join!)
        // - episode.r00 is also split across outer.part02.rar and outer.part03.rar
        var outerLimit1 = innerVolumes[0].Bytes.Length - 3_100; // splits episode.rar mid-payload
        var outerLimit2 = 3_100 + 4_500;                        // finishes episode.rar + first part of episode.r00
        var outerVolumes = SyntheticRarArchiveBuilder.BuildMultiVolume(
            ["Nocturne.S01E02.part01.rar", "Nocturne.S01E02.part02.rar", "Nocturne.S01E02.part03.rar"],
            rar5: rar5,
            entries:
            [
                new SyntheticRarArchiveBuilder.EntrySpec(innerVolumes[0].FileName, innerVolumes[0].Bytes),
                new SyntheticRarArchiveBuilder.EntrySpec(innerVolumes[1].FileName, innerVolumes[1].Bytes),
            ],
            payloadLimitsPerVolume: [outerLimit1, outerLimit2]);

        // Split outer volumes into small NNTP articles (2,048 bytes each) so article boundaries
        // fall squarely inside the inner video payload.
        using var client = new SyntheticNntpClient();
        var nzbFiles = outerVolumes
            .Select((v, idx) => client.AddFile(v.FileName, v.Bytes, maxSegmentSize: 2_048, idPrefix: $"nocturne-v{idx}"))
            .ToList();

        await using var harness = await QueueImportHarness.CreateAsync(
            lazyRarParsing: lazyParsing,
            ensureArticleExistenceCategories: "tv");

        var history = await harness.ImportNzbAsync(client, nzbFiles, jobName: "Nocturne.S01E02.1080p");

        Assert.True(
            history.DownloadStatus == HistoryItem.DownloadStatusOption.Completed,
            $"Expected Completed, got {history.DownloadStatus}: {history.FailMessage}");

        // Only Nocturne.S01E02.mkv is published; consumed inner episode.rar / episode.r00 must not be published.
        var published = await harness.GetPublishedFilesAsync(history.Id);
        var videoItem = Assert.Single(published);
        Assert.Equal("Nocturne.S01E02.mkv", videoItem.Name);
        Assert.Equal("/content/tv/Nocturne.S01E02.1080p/Nocturne.S01E02.mkv", videoItem.Path);
        Assert.Equal(videoBytes.Length, videoItem.FileSize);
        Assert.NotNull(videoItem.LastHealthCheck);

        // Article health checks verified every posted outer article.
        var expectedPostedArticles = nzbFiles.SelectMany(f => f.Segments.Select(s => s.MessageId)).ToHashSet();
        Assert.Subset(client.StatChecks.ToHashSet(), expectedPostedArticles);
        Assert.Equal(expectedPostedArticles.Count, client.StatChecks.Distinct().Count());

        var mpf = await harness.LoadMultipartFileAsync(videoItem);
        Assert.False(mpf.Metadata.IsLazy);
        Assert.Empty(mpf.Metadata.PendingParts);
        // Video spans: episode.rar(outer0 + outer1) + episode.r00(outer1 + outer2) = 4 FileParts.
        Assert.Equal(4, mpf.Metadata.FileParts.Length);
        foreach (var part in mpf.Metadata.FileParts)
        {
            Assert.Equal(0, part.SegmentIdByteRange.StartInclusive);
            Assert.True(part.FilePartByteRange.StartInclusive >= 0);
            Assert.True(part.FilePartByteRange.EndExclusive <= part.SegmentIdByteRange.EndExclusive);
        }

        // Compute exact join offsets within the logical video stream:
        var outerJoin1 = mpf.Metadata.FileParts[0].FilePartByteRange.Count;
        var innerVolumeJoin = outerJoin1 + mpf.Metadata.FileParts[1].FilePartByteRange.Count;
        var outerJoin2 = innerVolumeJoin + mpf.Metadata.FileParts[2].FilePartByteRange.Count;
        Assert.Equal(innerSplitPoint, innerVolumeJoin);
        Assert.True(outerJoin1 > 0 && outerJoin1 < innerVolumeJoin);
        Assert.True(outerJoin2 > innerVolumeJoin && outerJoin2 < videoBytes.Length);

        // Compute an NNTP article boundary inside part 0's payload (article size = 2048 in outer volume 0).
        var part0OuterStart = mpf.Metadata.FileParts[0].FilePartByteRange.StartInclusive;
        var articleBoundaryInVideo = 2_048L - part0OuterStart;
        Assert.True(articleBoundaryInVideo > 16 && articleBoundaryInVideo < outerJoin1 - 16);

        // 1. Sequential read across entire mounted file.
        await using var stream = new DavMultipartFileStream(mpf, client, readAheadBytes: 0, resolver: null);
        Assert.Equal(videoBytes.Length, stream.Length);
        var fullRead = new byte[videoBytes.Length];
        await stream.ReadExactlyAsync(fullRead);
        Assert.Equal(videoBytes, fullRead);
        Assert.Equal(0, await stream.ReadAsync(new byte[1]));

        // 2. Targeted seeks immediately before, at, and after every join + article boundary + backward seek + near EOF.
        var probePositions = new long[]
        {
            0,
            articleBoundaryInVideo - 1,
            articleBoundaryInVideo,
            articleBoundaryInVideo + 1,
            outerJoin1 - 1,
            outerJoin1,
            outerJoin1 + 1,
            innerVolumeJoin - 1,
            innerVolumeJoin,
            innerVolumeJoin + 1,
            outerJoin2 - 1,
            outerJoin2,
            outerJoin2 + 1,
            videoBytes.Length - 17, // near EOF
            videoBytes.Length - 1,  // last byte
            outerJoin1 - 50,        // backward seek crossing outer join
            innerVolumeJoin - 50,   // backward seek crossing inner volume join
            0,                      // backward seek back to start
        };

        foreach (var start in probePositions)
        {
            stream.Seek(start, SeekOrigin.Begin);
            var len = (int)Math.Min(128, videoBytes.Length - start);
            var slice = new byte[len];
            await stream.ReadExactlyAsync(slice);
            Assert.Equal(videoBytes[(int)start..((int)start + len)], slice);
            Assert.Equal(start + len, stream.Position);
        }

        // 3. WebDAV HTTP Range request crossing both an outer-fragment join and the inner-volume join.
        var rangeStart = outerJoin1 - 37;
        var rangeEnd = innerVolumeJoin + 113;
        var (statusCode, contentRange, contentLength, body) =
            await QueueImportHarness.ExecuteWebDavRangeRequestAsync(
                mpf,
                videoItem.Name,
                client,
                $"bytes={rangeStart}-{rangeEnd}");

        Assert.Equal(206, statusCode);
        Assert.Equal($"bytes {rangeStart}-{rangeEnd}/{videoBytes.Length}", contentRange);
        Assert.Equal(rangeEnd - rangeStart + 1, contentLength);
        Assert.Equal(videoBytes[(int)rangeStart..((int)rangeEnd + 1)], body);
    }

    [Theory]
    [InlineData(true)]  // with PAR2 sizes (inner .rar > 70% of NZB size!)
    [InlineData(false)] // without PAR2 sizes
    public async Task SingleInnerRarWithLazyParsingEnabledBailsOutToEagerAndStreamsExactBytes(bool includePar2)
    {
        var videoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(12_345, seed: 201);
        var innerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "single_episode.rar",
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("Single.Episode.mkv", videoBytes)]);

        // Single outer volume (or two outer volumes) wrapping the single inner .rar (>95% of outer size).
        var outerVols = SyntheticRarArchiveBuilder.BuildMultiVolume(
            ["Release.part01.rar", "Release.part02.rar"],
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec(innerVol.FileName, innerVol.Bytes)],
            payloadLimitsPerVolume: [innerVol.Bytes.Length / 2]);

        using var client = new SyntheticNntpClient();
        var nzbFiles = outerVols
            .Select((v, i) => client.AddFile(v.FileName, v.Bytes, maxSegmentSize: 4096, idPrefix: $"single-{i}"))
            .ToList();

        if (includePar2)
        {
            var par2Bytes = SyntheticRarArchiveBuilder.BuildPar2Index(
                outerVols.Select(v => (v.FileName, v.Bytes)).ToList());
            nzbFiles.Add(client.AddFile("Release.par2", par2Bytes, maxSegmentSize: 4096, idPrefix: "single-par2"));
        }

        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, nzbFiles, jobName: "Single.Inner.Rar");

        Assert.Equal(HistoryItem.DownloadStatusOption.Completed, history.DownloadStatus);
        var published = await harness.GetPublishedFilesAsync(history.Id);
        var videoItem = Assert.Single(published);
        Assert.Equal("Single.Episode.mkv", videoItem.Name);
        Assert.Equal(videoBytes.Length, videoItem.FileSize);

        var mpf = await harness.LoadMultipartFileAsync(videoItem);
        await using var stream = new DavMultipartFileStream(mpf, client, readAheadBytes: 0, resolver: null);
        var actual = new byte[videoBytes.Length];
        await stream.ReadExactlyAsync(actual);
        Assert.Equal(videoBytes, actual);
    }

    [Fact]
    public async Task NumberedPartRarInnerSetAndCaseInsensitiveOuterPartNamesStreamExactBytes()
    {
        var videoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(14_000, seed: 301);
        var innerVols = SyntheticRarArchiveBuilder.BuildMultiVolume(
            ["show.part01.rar", "show.part02.rar", "show.part03.rar"],
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("Show.S01E03.mkv", videoBytes)],
            payloadLimitsPerVolume: [5_000, 5_000]);

        // Mixed-case outer .PART01.RAR / .part02.rar tests case-insensitive GetArchiveName() grouping.
        var outerVols = SyntheticRarArchiveBuilder.BuildMultiVolume(
            ["Show.PART01.RAR", "Show.part02.rar"],
            rar5: true,
            entries: innerVols.Select(v => new SyntheticRarArchiveBuilder.EntrySpec(v.FileName, v.Bytes)).ToList(),
            payloadLimitsPerVolume: [innerVols[0].Bytes.Length + innerVols[1].Bytes.Length / 2]);

        using var client = new SyntheticNntpClient();
        var nzbFiles = outerVols
            .Select((v, i) => client.AddFile(v.FileName, v.Bytes, maxSegmentSize: 3000, idPrefix: $"partnn-{i}"))
            .ToList();

        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, nzbFiles, jobName: "Show.S01E03");

        Assert.Equal(HistoryItem.DownloadStatusOption.Completed, history.DownloadStatus);
        var videoItem = Assert.Single(await harness.GetPublishedFilesAsync(history.Id));
        Assert.Equal("Show.S01E03.mkv", videoItem.Name);
        Assert.Equal(videoBytes.Length, videoItem.FileSize);

        var mpf = await harness.LoadMultipartFileAsync(videoItem);
        await using var stream = new DavMultipartFileStream(mpf, client, readAheadBytes: 0, resolver: null);
        var actual = new byte[videoBytes.Length];
        await stream.ReadExactlyAsync(actual);
        Assert.Equal(videoBytes, actual);
    }

    [Fact]
    public async Task CompressedNonVideoCompanionAlongsideStoredInnerVideoDoesNotAbortVideo()
    {
        var videoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(9_000, seed: 401);
        var nfoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(256, seed: 402);

        // Inner RAR has a compressed .nfo (method m3) before the stored (m0) video.
        var innerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "release.rar",
            rar5: false,
            entries:
            [
                new SyntheticRarArchiveBuilder.EntrySpec("release.nfo", nfoBytes, CompressionMethod: 3),
                new SyntheticRarArchiveBuilder.EntrySpec("Episode.02.mkv", videoBytes, CompressionMethod: 0),
            ]);

        var outerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "outer.rar",
            rar5: false,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec(innerVol.FileName, innerVol.Bytes)]);

        using var client = new SyntheticNntpClient();
        var nzbFiles = new[] { client.AddFile(outerVol.FileName, outerVol.Bytes, maxSegmentSize: 4096, idPrefix: "comp-nfo") };

        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, nzbFiles, jobName: "Compressed.Companion");

        Assert.Equal(HistoryItem.DownloadStatusOption.Completed, history.DownloadStatus);
        var published = await harness.GetPublishedFilesAsync(history.Id);
        var videoItem = Assert.Single(published);
        Assert.Equal("Episode.02.mkv", videoItem.Name);
        Assert.Equal(videoBytes.Length, videoItem.FileSize);

        var mpf = await harness.LoadMultipartFileAsync(videoItem);
        await using var stream = new DavMultipartFileStream(mpf, client, readAheadBytes: 0, resolver: null);
        var actual = new byte[videoBytes.Length];
        await stream.ReadExactlyAsync(actual);
        Assert.Equal(videoBytes, actual);
    }

    [Fact]
    public async Task TwoIndependentSetsWithSameBasenameInSeparateDirectoriesStayDistinct()
    {
        var videoA = SyntheticRarArchiveBuilder.CreateDeterministicBytes(6_400, seed: 501);
        var videoB = SyntheticRarArchiveBuilder.CreateDeterministicBytes(7_200, seed: 502);

        var innerA = SyntheticRarArchiveBuilder.BuildMultiVolume(
            ["episode.rar", "episode.r00"],
            rar5: false,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("episode.mkv", videoA)],
            payloadLimitsPerVolume: [3_000]);

        var innerB = SyntheticRarArchiveBuilder.BuildMultiVolume(
            ["episode.rar", "episode.r00"],
            rar5: false,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("episode.mkv", videoB)],
            payloadLimitsPerVolume: [3_500]);

        var outerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "double.rar",
            rar5: false,
            entries:
            [
                new SyntheticRarArchiveBuilder.EntrySpec("cd1/episode.rar", innerA[0].Bytes),
                new SyntheticRarArchiveBuilder.EntrySpec("cd1/episode.r00", innerA[1].Bytes),
                new SyntheticRarArchiveBuilder.EntrySpec("cd2/episode.rar", innerB[0].Bytes),
                new SyntheticRarArchiveBuilder.EntrySpec("cd2/episode.r00", innerB[1].Bytes),
            ]);

        using var client = new SyntheticNntpClient();
        var nzbFiles = new[] { client.AddFile(outerVol.FileName, outerVol.Bytes, maxSegmentSize: 4096, idPrefix: "twodir") };

        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, nzbFiles, jobName: "Two.Dirs");

        Assert.Equal(HistoryItem.DownloadStatusOption.Completed, history.DownloadStatus);
        var published = await harness.GetPublishedFilesAsync(history.Id);
        Assert.Equal(2, published.Count);
        Assert.Equal("/content/tv/Two.Dirs/cd1/episode.mkv", published[0].Path);
        Assert.Equal("/content/tv/Two.Dirs/cd2/episode.mkv", published[1].Path);

        var bytesA = await ReadAllAsync(await harness.LoadMultipartFileAsync(published[0]), client);
        var bytesB = await ReadAllAsync(await harness.LoadMultipartFileAsync(published[1]), client);
        Assert.Equal(videoA, bytesA);
        Assert.Equal(videoB, bytesB);
    }

    [Fact]
    public async Task TwoIndependentOuterArchivesWithSameInnerBasenameStayDistinct()
    {
        var videoA = SyntheticRarArchiveBuilder.CreateDeterministicBytes(5_100, seed: 511);
        var videoB = SyntheticRarArchiveBuilder.CreateDeterministicBytes(5_900, seed: 512);

        var innerA = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "episode.rar",
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("episode.mkv", videoA)]);
        var innerB = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "episode.rar",
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("episode.mkv", videoB)]);

        var outerA = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "discA.rar",
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("episode.rar", innerA.Bytes)]);
        var outerB = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "discB.rar",
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("episode.rar", innerB.Bytes)]);

        using var client = new SyntheticNntpClient();
        var nzbFiles = new[]
        {
            client.AddFile(outerA.FileName, outerA.Bytes, maxSegmentSize: 4096, idPrefix: "outerA"),
            client.AddFile(outerB.FileName, outerB.Bytes, maxSegmentSize: 4096, idPrefix: "outerB"),
        };

        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, nzbFiles, jobName: "Two.Outer.Sets");

        Assert.Equal(HistoryItem.DownloadStatusOption.Completed, history.DownloadStatus);
        var published = await harness.GetPublishedFilesAsync(history.Id);
        Assert.Equal(2, published.Count);
        Assert.Contains(published, p => p.Name == "episode.mkv");
        Assert.Contains(published, p => p.Name == "episode (2).mkv");

        var actualBySize = new Dictionary<long, byte[]>();
        foreach (var item in published)
            actualBySize[item.FileSize!.Value] = await ReadAllAsync(await harness.LoadMultipartFileAsync(item), client);

        Assert.Equal(videoA, actualBySize[videoA.Length]);
        Assert.Equal(videoB, actualBySize[videoB.Length]);
    }

    [Fact]
    public async Task ClassicSceneRar4WithoutFirstVolumeFlagPackedOutOfOrderInRar5StreamsExactBytes()
    {
        // Mirrors real-world scene releases (e.g. CAKES) where classic RAR4
        // .rar/.r00/.r01 volumes omit ArchiveFlagsV4.FIRST_VOLUME (0x0100) and
        // are packed in non-sequential order inside a RAR5 outer archive.
        var videoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(15_000, seed: 1001);
        var innerVols = SyntheticRarArchiveBuilder.BuildMultiVolume(
            ["dexter.s02e01.rar", "dexter.s02e01.r00", "dexter.s02e01.r01"],
            rar5: false,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("Dexter.Resurrection.S02E01.mkv", videoBytes)],
            payloadLimitsPerVolume: [5_000, 5_000],
            omitRar4FirstVolumeFlag: true);

        // Pack inner volumes in scrambled order (.r01, .rar, .r00) under a release subfolder inside RAR5 outer volumes.
        var outerEntries = new[]
        {
            new SyntheticRarArchiveBuilder.EntrySpec("Dexter.S02E01/dexter.s02e01.r01", innerVols[2].Bytes),
            new SyntheticRarArchiveBuilder.EntrySpec("Dexter.S02E01/dexter.s02e01.rar", innerVols[0].Bytes),
            new SyntheticRarArchiveBuilder.EntrySpec("Dexter.S02E01/dexter.s02e01.r00", innerVols[1].Bytes),
        };
        var outerVols = SyntheticRarArchiveBuilder.BuildMultiVolume(
            ["Z4yyvwV8QBKirCn3I.part1.rar", "Z4yyvwV8QBKirCn3I.part2.rar"],
            rar5: true,
            entries: outerEntries,
            payloadLimitsPerVolume: [innerVols[2].Bytes.Length + innerVols[0].Bytes.Length / 2]);

        using var client = new SyntheticNntpClient();
        var nzbFiles = outerVols
            .Select((v, i) => client.AddFile(v.FileName, v.Bytes, maxSegmentSize: 3000, idPrefix: $"cakes-{i}"))
            .ToList();

        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, nzbFiles, jobName: "Dexter.Resurrection.S02E01");

        Assert.True(
            history.DownloadStatus == HistoryItem.DownloadStatusOption.Completed,
            $"Expected Completed, got {history.DownloadStatus}: {history.FailMessage}");
        var videoItem = Assert.Single(await harness.GetPublishedFilesAsync(history.Id));
        Assert.Equal("Dexter.Resurrection.S02E01.mkv", videoItem.Name);
        Assert.Equal("/content/tv/Dexter.Resurrection.S02E01/Dexter.S02E01/Dexter.Resurrection.S02E01.mkv", videoItem.Path);
        Assert.Equal(videoBytes.Length, videoItem.FileSize);

        var actual = await ReadAllAsync(await harness.LoadMultipartFileAsync(videoItem), client);
        Assert.Equal(videoBytes, actual);
    }

    [Fact]
    public async Task ExtendedClassicRar4BeyondR99WithS00ContinuationStreamsExactBytes()
    {
        // 102 inner volumes: .rar, .r00..r99, .s00
        const int volumeCount = 102;
        const int chunkSize = 64;
        var videoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(volumeCount * chunkSize, seed: 1002);
        var names = new string[volumeCount];
        names[0] = "movie.rar";
        for (var i = 0; i < 100; i++)
            names[i + 1] = $"movie.r{i:D2}";
        names[101] = "movie.s00";

        var limits = Enumerable.Repeat(chunkSize, volumeCount - 1).ToArray();
        var innerVols = SyntheticRarArchiveBuilder.BuildMultiVolume(
            names,
            rar5: false,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("Movie.2026.mkv", videoBytes)],
            payloadLimitsPerVolume: limits,
            omitRar4FirstVolumeFlag: true);

        var outerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "outer.rar",
            rar5: true,
            entries: innerVols.Select(v => new SyntheticRarArchiveBuilder.EntrySpec(v.FileName, v.Bytes)).ToList());

        using var client = new SyntheticNntpClient();
        var nzbFiles = new[] { client.AddFile(outerVol.FileName, outerVol.Bytes, maxSegmentSize: 8192, idPrefix: "ext-s00") };

        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, nzbFiles, jobName: "Extended.Legacy.Rar4");

        Assert.True(
            history.DownloadStatus == HistoryItem.DownloadStatusOption.Completed,
            $"Expected Completed, got {history.DownloadStatus}: {history.FailMessage}");
        var videoItem = Assert.Single(await harness.GetPublishedFilesAsync(history.Id));
        Assert.Equal("Movie.2026.mkv", videoItem.Name);
        Assert.Equal(videoBytes.Length, videoItem.FileSize);

        var actual = await ReadAllAsync(await harness.LoadMultipartFileAsync(videoItem), client);
        Assert.Equal(videoBytes, actual);
    }

    [Fact]
    public async Task MissingFirstPartRarVolumeWithoutRar4FirstVolumeFlagIsRejectedAsIncomplete()
    {
        var videoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(8_000, seed: 1003);
        var innerVols = SyntheticRarArchiveBuilder.BuildMultiVolume(
            ["episode.part01.rar", "episode.part02.rar"],
            rar5: false,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("Episode.02.mkv", videoBytes)],
            payloadLimitsPerVolume: [4_000],
            omitRar4FirstVolumeFlag: true);

        // Include only part02.rar (missing part01.rar).
        var outerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "outer.rar",
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec(innerVols[1].FileName, innerVols[1].Bytes)]);

        using var client = new SyntheticNntpClient();
        var nzbFiles = new[] { client.AddFile(outerVol.FileName, outerVol.Bytes, maxSegmentSize: 4096, idPrefix: "missing-p1") };

        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, nzbFiles, jobName: "Missing.Part01");

        Assert.Equal(HistoryItem.DownloadStatusOption.Failed, history.DownloadStatus);
        Assert.NotNull(history.FailMessage);
        Assert.Contains("incomplete", history.FailMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await harness.GetPublishedFilesAsync(history.Id));
    }

    [Fact]
    public async Task MissingRequiredInnerVolumePublishesNothingAndReportsSpecificQueueFailure()
    {
        var videoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(8_000, seed: 601);
        var innerVols = SyntheticRarArchiveBuilder.BuildMultiVolume(
            ["episode.rar", "episode.r00"],
            rar5: false,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("episode.mkv", videoBytes)],
            payloadLimitsPerVolume: [4_000]);

        // Omit episode.r00 from the outer archive.
        var outerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "broken.rar",
            rar5: false,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec(innerVols[0].FileName, innerVols[0].Bytes)]);

        using var client = new SyntheticNntpClient();
        var nzbFiles = new[] { client.AddFile(outerVol.FileName, outerVol.Bytes, maxSegmentSize: 4096, idPrefix: "missing-vol") };

        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, nzbFiles, jobName: "Missing.Inner.Volume");

        Assert.Equal(HistoryItem.DownloadStatusOption.Failed, history.DownloadStatus);
        Assert.NotNull(history.FailMessage);
        Assert.NotEqual("No importable videos found.", history.FailMessage);
        Assert.Contains("incomplete", history.FailMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await harness.GetPublishedFilesAsync(history.Id));
    }

    [Fact]
    public async Task CompressedInnerVideoPublishesNothingAndReportsCompressionReason()
    {
        var videoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(6_000, seed: 701);
        var innerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "compressed.rar",
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("episode.mkv", videoBytes, CompressionMethod: 3)]);

        var outerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "outer.rar",
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec(innerVol.FileName, innerVol.Bytes)]);

        using var client = new SyntheticNntpClient();
        var nzbFiles = new[] { client.AddFile(outerVol.FileName, outerVol.Bytes, maxSegmentSize: 4096, idPrefix: "comp-vid") };

        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, nzbFiles, jobName: "Compressed.Inner.Video");

        Assert.Equal(HistoryItem.DownloadStatusOption.Failed, history.DownloadStatus);
        Assert.NotNull(history.FailMessage);
        Assert.Contains("m3", history.FailMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await harness.GetPublishedFilesAsync(history.Id));
    }

    [Theory]
    [InlineData(false)] // encrypted inner payload
    [InlineData(true)]  // encrypted inner headers
    public async Task EncryptedInnerRarPublishesNothingAndReportsEncryptionReason(bool encryptedHeaders)
    {
        var videoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(4_096, seed: 711);
        var innerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "secret.rar",
            rar5: true,
            entries:
            [
                new SyntheticRarArchiveBuilder.EntrySpec(
                    "episode.mkv",
                    videoBytes,
                    EncryptedPayload: !encryptedHeaders),
            ],
            encryptedHeaders: encryptedHeaders,
            password: RarPrefixFixture.Password);

        var outerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "outer.rar",
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec(innerVol.FileName, innerVol.Bytes)]);

        using var client = new SyntheticNntpClient();
        var nzbFiles = new[] { client.AddFile(outerVol.FileName, outerVol.Bytes, maxSegmentSize: 4096, idPrefix: "enc-inner") };

        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, nzbFiles, jobName: "Encrypted.Inner");

        Assert.Equal(HistoryItem.DownloadStatusOption.Failed, history.DownloadStatus);
        Assert.NotNull(history.FailMessage);
        Assert.Contains("encrypted", history.FailMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await harness.GetPublishedFilesAsync(history.Id));
    }

    [Fact]
    public async Task OuterEncryptedNestedRarPublishesNothingAndReportsOuterEncryptionReason()
    {
        var videoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(4_096, seed: 721);
        var innerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "episode.rar",
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("episode.mkv", videoBytes)]);

        // Outer archive is encrypted with password passed via NZB filename {{password}}.
        var outerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "outer.rar",
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec(innerVol.FileName, innerVol.Bytes, EncryptedPayload: true)],
            encryptedHeaders: false,
            password: RarPrefixFixture.Password);

        using var client = new SyntheticNntpClient();
        var nzbFiles = new[] { client.AddFile(outerVol.FileName, outerVol.Bytes, maxSegmentSize: 4096, idPrefix: "enc-outer") };

        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(
            client,
            nzbFiles,
            jobName: "Outer.Encrypted",
            fileName: $"Outer.Encrypted{{{{{RarPrefixFixture.Password}}}}}.nzb");

        Assert.Equal(HistoryItem.DownloadStatusOption.Failed, history.DownloadStatus);
        Assert.NotNull(history.FailMessage);
        Assert.Contains("encrypted outer", history.FailMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await harness.GetPublishedFilesAsync(history.Id));
    }

    [Fact]
    public async Task UnrelatedPlayableSiblingIsPreservedWhenNestedSetIsIncomplete()
    {
        var nestedVideoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(6_000, seed: 801);
        var bonusVideoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(4_200, seed: 802);

        var innerVols = SyntheticRarArchiveBuilder.BuildMultiVolume(
            ["episode.rar", "episode.r00"],
            rar5: false,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("episode.mkv", nestedVideoBytes)],
            payloadLimitsPerVolume: [3_000]);

        // Outer archive contains an incomplete inner RAR (missing episode.r00) AND an unrelated playable bonus.mkv.
        var outerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "mixed.rar",
            rar5: false,
            entries:
            [
                new SyntheticRarArchiveBuilder.EntrySpec(innerVols[0].FileName, innerVols[0].Bytes),
                new SyntheticRarArchiveBuilder.EntrySpec("bonus.mkv", bonusVideoBytes),
            ]);

        using var client = new SyntheticNntpClient();
        var nzbFiles = new[] { client.AddFile(outerVol.FileName, outerVol.Bytes, maxSegmentSize: 4096, idPrefix: "mixed") };

        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, nzbFiles, jobName: "Mixed.Sibling");

        Assert.Equal(HistoryItem.DownloadStatusOption.Completed, history.DownloadStatus);
        var published = await harness.GetPublishedFilesAsync(history.Id);
        Assert.DoesNotContain(published, p => p.Name == "episode.mkv");
        var bonusItem = Assert.Single(published, p => p.Name == "bonus.mkv");
        Assert.Equal(bonusVideoBytes.Length, bonusItem.FileSize);

        var actual = await ReadAllAsync(await harness.LoadMultipartFileAsync(bonusItem), client);
        Assert.Equal(bonusVideoBytes, actual);
    }

    [Fact]
    public async Task IncompleteOuterFragmentDoesNotAbortAnIndependentPlayableArchive()
    {
        var inner = SyntheticRarArchiveBuilder.BuildSingleVolume("episode.rar", true,
            [new("episode.mkv", new byte[7_000])]);
        var outer = SyntheticRarArchiveBuilder.BuildMultiVolume(
            ["discA.part1.rar", "discA.part2.rar"], true, [new(inner.FileName, inner.Bytes)], [2_000]);
        var video = SyntheticRarArchiveBuilder.CreateDeterministicBytes(6_000, 27);
        var bonus = SyntheticRarArchiveBuilder.BuildSingleVolume("discB.rar", true, [new("bonus.mkv", video)]);
        using var client = new SyntheticNntpClient();
        var broken = client.AddFile(outer[0].FileName, outer[0].Bytes, 4_096, "missing-outer");
        var playable = client.AddFile(bonus.FileName, bonus.Bytes, 4_096, "bonus");
        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, [broken, playable]);
        Assert.Equal(HistoryItem.DownloadStatusOption.Completed, history.DownloadStatus);
        var item = Assert.Single(await harness.GetPublishedFilesAsync(history.Id));
        Assert.Equal(video, await ReadAllAsync(await harness.LoadMultipartFileAsync(item), client));
    }

    [Fact]
    public async Task SingleObfuscatedNestedVideoIsRenamedToMountDirectoryName()
    {
        var videoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(5_000, seed: 851);
        var innerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "episode.rar",
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("b082fa0beaa644d3aa01045d5b8d0b36.mkv", videoBytes)]);
        var outerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "outer.rar",
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec(innerVol.FileName, innerVol.Bytes)]);

        using var client = new SyntheticNntpClient();
        var nzbFiles = new[] { client.AddFile(outerVol.FileName, outerVol.Bytes, maxSegmentSize: 4096, idPrefix: "obf-nested") };

        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, nzbFiles, jobName: "Nocturne.S01E02.1080p");

        Assert.Equal(HistoryItem.DownloadStatusOption.Completed, history.DownloadStatus);
        var videoItem = Assert.Single(await harness.GetPublishedFilesAsync(history.Id));
        Assert.Equal("Nocturne.S01E02.1080p.mkv", videoItem.Name);
        Assert.Equal(videoBytes.Length, videoItem.FileSize);

        var actual = await ReadAllAsync(await harness.LoadMultipartFileAsync(videoItem), client);
        Assert.Equal(videoBytes, actual);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public async Task NormalSingleLayerVideoArchiveKeepsLazyFastPathAndStreamsExactBytes(int shift)
    {
        var videoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(13_500, seed: 901);
        var outerVols = SyntheticRarArchiveBuilder.BuildMultiVolume(
            ["Movie.part01.rar", "Movie.part02.rar", "Movie.part03.rar", "Movie.part04.rar", "Movie.part05.rar"],
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("Movie.2026.mkv", videoBytes)],
            // Opposing changes leave the total unchanged but move a boundary.
            payloadLimitsPerVolume: [3_000, 3_000, 3_000 + shift, 3_000 - shift]);

        using var client = new SyntheticNntpClient();
        var nzbFiles = outerVols
            .Select((v, i) => client.AddFile(v.FileName, v.Bytes, maxSegmentSize: 4096, idPrefix: $"normal-{i}"))
            .ToList();

        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, nzbFiles, jobName: "Normal.Movie");

        Assert.Equal(HistoryItem.DownloadStatusOption.Completed, history.DownloadStatus);
        var videoItem = Assert.Single(await harness.GetPublishedFilesAsync(history.Id));
        Assert.Equal("Movie.2026.mkv", videoItem.Name);
        Assert.Equal(videoBytes.Length, videoItem.FileSize);

        // Interior volumes stay deferred until playback.
        Assert.DoesNotContain("normal-2-0@test.nzb", client.BodyReads);

        Assert.DoesNotContain("normal-3-0@test.nzb", client.BodyReads);
        using var scope = harness.UseBlobStore();
        var mpf = await harness.LoadMultipartFileAsync(videoItem);
        Assert.True(mpf.Metadata.IsLazy);
        Assert.Equal(videoBytes.Length, mpf.Metadata.ExpectedRarFileSize);
        using var resolver = new NzbWebDAV.Services.LazyRarResolver(client, harness.ConfigManager);
        await using var stream = new DavMultipartFileStream(mpf, client, readAheadBytes: 0, resolver);
        var actual = new byte[stream.Length];
        await stream.ReadExactlyAsync(actual);
        Assert.Equal(videoBytes, actual);
        Assert.False(mpf.Metadata.IsLazy);
        Assert.Equal(3_000 + shift, mpf.Metadata.FileParts[2].FilePartByteRange.Count);
        Assert.Equal(3_000 - shift, mpf.Metadata.FileParts[3].FilePartByteRange.Count);
    }

    [Fact]
    public async Task ProviderReadFailureAndCancellationPropagateInsteadOfLookingUnsupported()
    {
        var videoBytes = SyntheticRarArchiveBuilder.CreateDeterministicBytes(4_000, seed: 951);
        var innerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "episode.rar",
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec("episode.mkv", videoBytes)]);
        var outerVol = SyntheticRarArchiveBuilder.BuildSingleVolume(
            "outer.rar",
            rar5: true,
            entries: [new SyntheticRarArchiveBuilder.EntrySpec(innerVol.FileName, innerVol.Bytes)]);

        using var client = new SyntheticNntpClient();
        var nzbFile = client.AddFile(outerVol.FileName, outerVol.Bytes, maxSegmentSize: 16_384, idPrefix: "prov-err");

        // Run eager RarProcessor first to get the StoredFileSegment.
        var rarProc = new RarProcessor(
            new NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos.GetFileInfosStep.FileInfo
            {
                NzbFile = nzbFile,
                FileName = outerVol.FileName,
                FileSize = outerVol.Bytes.Length,
                IsRar = true,
                ReleaseDate = DateTimeOffset.UnixEpoch,
                First16KB = outerVol.Bytes,
            },
            client,
            password: null,
            CancellationToken.None);
        var rarResult = Assert.IsType<RarProcessor.Result>(await rarProc.ProcessAsync());

        // 1. Cancellation must throw OperationCanceledException.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NestedRarExpansionStep.ExpandAsync([rarResult], client, cts.Token));

        // 2. Provider article-not-found during inner header read must propagate, not be swallowed as skip reason.
        client.OnBodyRead = id => new UsenetArticleNotFoundException(id);
        await Assert.ThrowsAsync<UsenetArticleNotFoundException>(() =>
            NestedRarExpansionStep.ExpandAsync([rarResult], client, CancellationToken.None));
    }

    private static async Task<byte[]> ReadAllAsync(DavMultipartFile mpf, SyntheticNntpClient client)
    {
        await using var stream = new DavMultipartFileStream(mpf, client, readAheadBytes: 0, resolver: null);
        var buf = new byte[stream.Length];
        await stream.ReadExactlyAsync(buf);
        return buf;
    }

    private static NzbFile MakeNzb(string prefix, long bytes) => new()
    {
        Subject = prefix,
        Segments = { new NzbSegment { MessageId = $"{prefix}-0", Bytes = bytes, Number = 1 } },
    };

    private static RarProcessor.StoredFileSegment MakeOuterSegment(
        NzbFile nzbFile,
        long partSize,
        string archiveName,
        int partNumber,
        string pathWithinArchive,
        long dataStart,
        long dataLength,
        long uncompressedSize,
        bool isSplitBefore,
        bool isSplitAfter) => new()
    {
        NzbFile = nzbFile,
        PartSize = partSize,
        ArchiveName = archiveName,
        PartNumber = new RarProcessor.PartNumber
        {
            PartNumberFromHeader = partNumber,
            PartNumberFromFilename = partNumber,
        },
        ReleaseDate = DateTimeOffset.UnixEpoch,
        PathWithinArchive = pathWithinArchive,
        ByteRangeWithinPart = LongRange.FromStartAndSize(dataStart, dataLength),
        AesParams = null,
        FileUncompressedSize = uncompressedSize,
        IsSplitBefore = isSplitBefore,
        IsSplitAfter = isSplitAfter,
        IsSolid = false,
    };
}
