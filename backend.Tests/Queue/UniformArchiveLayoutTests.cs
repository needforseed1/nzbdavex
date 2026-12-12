using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Par2Recovery.Packets;
using NzbWebDAV.Queue.DeobfuscationSteps._1.FetchFirstSegment;
using NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;
using NzbWebDAV.Queue.FileAggregators;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Streams;
using NzbWebDAV.Tests.Services;
using UsenetSharp.Models;
using UsenetSharp.Streams;
using FileInfo = NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos.GetFileInfosStep.FileInfo;

namespace NzbWebDAV.Tests.Queue;

public class UniformArchiveLayoutTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LazyRarProcessorBuildsCompleteMapOnlyFromAllRetainedPrefixesWithoutProviderReads(bool rar5)
    {
        var fixture = new RarPrefixFixture(rar5);
        const int volumeCount = 5;
        const long volSize = 2000;

        // Measure header lengths for vol[0], vol[1], and vol[4] to compute exact payload per volume.
        var probe0 = fixture.Volume(1000, 9999, first: true, last: false, volumeNumber: 0);
        var probe1 = fixture.Volume(1000, 9999, first: false, last: false, volumeNumber: 1);
        var probeLast = fixture.Volume(500, 9999, first: false, last: true, volumeNumber: volumeCount - 1);

        var data0 = volSize - probe0.Length;
        var data1 = volSize - probe1.Length;
        const long dataLast = 777;
        var totalSize = data0 + data1 * (volumeCount - 2) + dataLast;
        var lastVolSize = probeLast.Length + dataLast;

        var prefix0 = fixture.Volume(data0, totalSize, first: true, last: false, volumeNumber: 0);
        var prefix1 = fixture.Volume(data1, totalSize, first: false, last: false, volumeNumber: 1);
        var prefixLast = fixture.Volume(dataLast, totalSize, first: false, last: true, volumeNumber: volumeCount - 1);

        var files = new List<FileInfo>
        {
            MakeRarFile("Movie.part01.rar", "seg-0", prefix0, volSize),
            MakeRarFile("Movie.part02.rar", "seg-1", prefix1, volSize),
            MakeRarFile("Movie.part03.rar", "seg-2", fixture.Volume(data1, totalSize, false, false, volumeNumber: 2), volSize),
            MakeRarFile("Movie.part04.rar", "seg-3", fixture.Volume(data1, totalSize, false, false, volumeNumber: 3), volSize),
            MakeRarFile("Movie.part05.rar", "seg-4", prefixLast, lastVolSize),
        };

        using var client = new StrictNoNetworkClient();
        var processor = new LazyRarProcessor(files, client, new ConfigManager(), password: null, CancellationToken.None);
        var result = Assert.IsType<LazyRarProcessor.Result>(await processor.ProcessAsync());

        Assert.NotNull(result.UniformCompleteFileParts);
        Assert.Equal(volumeCount, result.UniformCompleteFileParts.Length);
        Assert.Empty(result.PendingParts);
        Assert.Equal(totalSize, result.UniformCompleteFileParts.Sum(p => p.FilePartByteRange.Count));
        Assert.Equal(prefix0.Length, result.UniformCompleteFileParts[0].FilePartByteRange.StartInclusive);
        Assert.Equal(prefix1.Length, result.UniformCompleteFileParts[2].FilePartByteRange.StartInclusive);
        Assert.Equal(data1, result.UniformCompleteFileParts[2].FilePartByteRange.Count);
        Assert.Equal(prefixLast.Length, result.UniformCompleteFileParts[4].FilePartByteRange.StartInclusive);
        Assert.Equal(dataLast, result.UniformCompleteFileParts[4].FilePartByteRange.Count);

        // Verify RarAggregator persists a non-lazy DavMultipartFile even when checkedFullHealth is false.
        await using var ctx = new DavDatabaseContext(
            new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite("Data Source=:memory:").Options);
        var dbClient = new DavDatabaseClient(ctx);
        var mount = new DavItem
        {
            Id = Guid.NewGuid(),
            Name = "mount",
            Path = "/mount",
            Type = DavItem.ItemType.Directory,
            SubType = DavItem.ItemSubType.Directory,
            HistoryItemId = Guid.NewGuid(),
        };
        new RarAggregator(dbClient, mount, checkedFullHealth: false, allowCompleteLazyMap: false)
            .UpdateDatabase([result]);

        var multipart = Assert.Single(ctx.BlobMultipartFiles);
        Assert.False(multipart.Metadata.IsLazy);
        Assert.Equal(volumeCount, multipart.Metadata.FileParts.Length);
        Assert.Equal(totalSize, multipart.Metadata.FileParts.Sum(p => p.FilePartByteRange.Count));
    }

    [Fact]
    public async Task LazyRarProcessorAccountsForRar5VintGrowthAcrossVolume128Boundary()
    {
        var fixture = new RarPrefixFixture(rar5: true);
        const int volumeCount = 132; // vol[0..131]; k=128, 129, 130 are middle volumes with 2-byte vint
        const long volSize = 100_000;

        // First compute exact header lengths with 1-byte vs 2-byte volume numbers.
        var probe0 = fixture.Volume(90_000, 12_000_000, first: true, last: false, volumeNumber: 0);
        var probe1 = fixture.Volume(90_000, 12_000_000, first: false, last: false, volumeNumber: 1);
        var probe128 = fixture.Volume(90_000, 12_000_000, first: false, last: false, volumeNumber: 128);
        var probeLast = fixture.Volume(40_000, 12_000_000, first: false, last: true, volumeNumber: volumeCount - 1);
        Assert.Equal(probe1.Length + 1, probe128.Length);

        var data0 = volSize - probe0.Length;
        var data1 = volSize - probe1.Length;
        var data128 = volSize - probe128.Length; // data1 - 1
        const long dataLast = 42_345;
        // k = 1..127 (127 volumes) have data1; k = 128..130 (3 volumes) have data1 - 1; k = 131 has dataLast.
        var totalSize = data0 + data1 * 127L + data128 * 3L + dataLast;
        var lastVolSize = probeLast.Length + dataLast;

        var prefix0 = fixture.Volume(data0, totalSize, first: true, last: false, volumeNumber: 0);
        var prefix1 = fixture.Volume(data1, totalSize, first: false, last: false, volumeNumber: 1);
        var prefixLast = fixture.Volume(dataLast, totalSize, first: false, last: true, volumeNumber: volumeCount - 1);
        // Re-verify stable vint lengths after substituting exact totalSize.
        Assert.Equal(probe0.Length, prefix0.Length);
        Assert.Equal(probe1.Length, prefix1.Length);
        Assert.Equal(probeLast.Length, prefixLast.Length);

        var files = new List<FileInfo>(volumeCount);
        for (var i = 0; i < volumeCount; i++)
        {
            var prefix = i == 0 ? prefix0 : i == 1 ? prefix1 : i == volumeCount - 1 ? prefixLast :
                fixture.Volume(i < 128 ? data1 : data128, totalSize, false, false, volumeNumber: i);
            var size = i == volumeCount - 1 ? lastVolSize : volSize;
            files.Add(MakeRarFile($"Release.part{i + 1:D3}.rar", $"seg-{i}", prefix, size));
        }

        using var client = new StrictNoNetworkClient();
        var processor = new LazyRarProcessor(files, client, new ConfigManager(), password: null, CancellationToken.None);
        var result = Assert.IsType<LazyRarProcessor.Result>(await processor.ProcessAsync());

        Assert.NotNull(result.UniformCompleteFileParts);
        Assert.Equal(volumeCount, result.UniformCompleteFileParts.Length);
        Assert.Equal(totalSize, result.UniformCompleteFileParts.Sum(p => p.FilePartByteRange.Count));
        // k=127 uses base offset/size; k=128 shifts +1 offset / -1 payload size.
        Assert.Equal(prefix1.Length, result.UniformCompleteFileParts[127].FilePartByteRange.StartInclusive);
        Assert.Equal(data1, result.UniformCompleteFileParts[127].FilePartByteRange.Count);
        Assert.Equal(prefix1.Length + 1, result.UniformCompleteFileParts[128].FilePartByteRange.StartInclusive);
        Assert.Equal(data1 - 1, result.UniformCompleteFileParts[128].FilePartByteRange.Count);
        Assert.Equal(prefixLast.Length, result.UniformCompleteFileParts[131].FilePartByteRange.StartInclusive);
        Assert.Equal(dataLast, result.UniformCompleteFileParts[131].FilePartByteRange.Count);
    }

    [Fact]
    public async Task LazyRarProcessorDoesNotProjectAcrossDeferredVolumesEvenWhenSizesMatch()
    {
        var fixture = new RarPrefixFixture(rar5: true);
        const long volSize = 2000;
        var probe0 = fixture.Volume(1000, 9999, first: true, last: false, volumeNumber: 0);
        var probe1 = fixture.Volume(1000, 9999, first: false, last: false, volumeNumber: 1);
        var probeLast = fixture.Volume(500, 9999, first: false, last: true, volumeNumber: 3);
        var data0 = volSize - probe0.Length;
        var data1 = volSize - probe1.Length;
        const long dataLast = 500;
        var exactTotal = data0 + data1 * 2 + dataLast;
        var lastVolSize = probeLast.Length + dataLast;

        // Even an exact total plus uniform PAR2 sizes does not prove the missing offset.
        var mismatchFiles = new List<FileInfo>
        {
            MakeRarFile("Movie.part01.rar", "seg-0", fixture.Volume(data0, exactTotal, true, false, volumeNumber: 0), volSize),
            MakeRarFile("Movie.part02.rar", "seg-1", fixture.Volume(data1, exactTotal, false, false, volumeNumber: 1), volSize),
            MakeRarFile("Movie.part03.rar", "seg-2", null, volSize),
            MakeRarFile("Movie.part04.rar", "seg-3", fixture.Volume(dataLast, exactTotal, false, true, volumeNumber: 3), lastVolSize),
        };
        using var client = new StrictNoNetworkClient();
        var mismatchResult = Assert.IsType<LazyRarProcessor.Result>(
            await new LazyRarProcessor(mismatchFiles, client, new ConfigManager(), null, CancellationToken.None).ProcessAsync());
        Assert.Null(mismatchResult.UniformCompleteFileParts);
        Assert.Equal(3, mismatchResult.PendingParts.Length);

        // A different PAR2 size also leaves the middle volume pending.
        var par2MismatchFiles = new List<FileInfo>
        {
            MakeRarFile("Movie.part01.rar", "seg-0", fixture.Volume(data0, exactTotal, true, false, volumeNumber: 0), volSize),
            MakeRarFile("Movie.part02.rar", "seg-1", fixture.Volume(data1, exactTotal, false, false, volumeNumber: 1), volSize),
            MakeRarFile("Movie.part03.rar", "seg-2", null, volSize - 16),
            MakeRarFile("Movie.part04.rar", "seg-3", fixture.Volume(dataLast, exactTotal, false, true, volumeNumber: 3), lastVolSize),
        };
        var par2Result = Assert.IsType<LazyRarProcessor.Result>(
            await new LazyRarProcessor(par2MismatchFiles, client, new ConfigManager(), null, CancellationToken.None).ProcessAsync());
        Assert.Null(par2Result.UniformCompleteFileParts);
        Assert.Equal(3, par2Result.PendingParts.Length);
    }

    [Fact]
    public void IdentifiesContiguous7zAndMultipartMkvArchivesAndDefersMiddleVolumes()
    {
        var sevenZipFiles = new List<NzbFile>
        {
            MakeNzbFile("\"Movie.2025.7z.001\"", 10, 1000),
            MakeNzbFile("\"Movie.2025.7z.002\"", 10, 1000),
            MakeNzbFile("\"Movie.2025.7z.003\"", 10, 1000),
            MakeNzbFile("\"Movie.2025.7z.004\"", 10, 1000),
            MakeNzbFile("\"Movie.2025.7z.005\"", 10, 1000),
            MakeNzbFile("\"Movie.2025.par2\"", 1, 500),
        };

        Assert.True(SevenZipProcessor.TryIdentifySingleContiguous7zArchive(sevenZipFiles, [], out var deferred7z));
        Assert.Equal(3, deferred7z.Count);
        Assert.DoesNotContain(sevenZipFiles[0], deferred7z);
        Assert.Contains(sevenZipFiles[1], deferred7z);
        Assert.Contains(sevenZipFiles[2], deferred7z);
        Assert.Contains(sevenZipFiles[3], deferred7z);
        Assert.DoesNotContain(sevenZipFiles[4], deferred7z);

        // Bare .7z mixed in or gapped sequence must reject.
        var mixed7z = new List<NzbFile>(sevenZipFiles) { MakeNzbFile("\"Movie.2025.7z\"", 1, 500) };
        Assert.False(SevenZipProcessor.TryIdentifySingleContiguous7zArchive(mixed7z, [], out _));

        var mkvFiles = new List<NzbFile>
        {
            MakeNzbFile("\"Movie.2025.mkv.003\"", 10, 1000),
            MakeNzbFile("\"Movie.2025.mkv.001\"", 10, 1000),
            MakeNzbFile("\"Movie.2025.mkv.004\"", 10, 1000),
            MakeNzbFile("\"Movie.2025.mkv.002\"", 10, 1000),
        };
        Assert.True(MultipartMkvProcessor.TryIdentifySingleContiguousMultipartMkv(mkvFiles, [], out var deferredMkv));
        Assert.Equal(2, deferredMkv.Count);
        Assert.DoesNotContain(mkvFiles[1], deferredMkv); // .001 kept
        Assert.DoesNotContain(mkvFiles[2], deferredMkv); // .004 kept
        Assert.Contains(mkvFiles[3], deferredMkv);       // .002 deferred
        Assert.Contains(mkvFiles[0], deferredMkv);       // .003 deferred
    }

    [Fact]
    public void DeferredMultipartVolumesInheritReleaseDateAndMatchRenamedPar2()
    {
        var v1 = MakeNzbFile("\"short.7z.001\"", 10, 1000);
        var v2 = MakeNzbFile("\"short.7z.002\"", 10, 1000);
        var v3 = MakeNzbFile("\"short.7z.003\"", 10, 1000);
        var releaseDate = new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.Zero);
        var prefix1 = BuildStored7zArchive("movie.mkv", new byte[1200])[..64];

        var segments = new List<FetchFirstSegmentsStep.NzbFileWithFirstSegment>
        {
            new() { NzbFile = v1, First16KB = prefix1, Header = null, MissingFirstSegment = false, ReleaseDate = releaseDate },
            new() { NzbFile = v2, First16KB = null, Header = null, MissingFirstSegment = true, DeferredMultipartVolume = true, ReleaseDate = DateTimeOffset.UtcNow },
            new() { NzbFile = v3, First16KB = [1, 2, 3, 4], Header = null, MissingFirstSegment = false, ReleaseDate = releaseDate },
        };

        var par2 = new List<FileDesc>
        {
            new TestFileDesc("Real.Movie.2025.7z.001", 9800, prefix1),
            new TestFileDesc("Real.Movie.2025.7z.002", 9800),
            new TestFileDesc("Real.Movie.2025.7z.003", 9700, [1, 2, 3, 4]),
        };

        var infos = GetFileInfosStep.GetFileInfos(segments, par2);
        Assert.Equal(
            ["Real.Movie.2025.7z.001", "Real.Movie.2025.7z.002", "Real.Movie.2025.7z.003"],
            infos.Select(i => i.FileName));
        Assert.Equal(new long?[] { 9800, 9800, 9700 }, infos.Select(i => i.FileSize));
        Assert.Equal(releaseDate, infos[1].ReleaseDate);
        Assert.All(infos, i => Assert.False(i.IsRar));
    }

    [Fact]
    public void TryReadSignatureHeaderTotalSizeValidatesMagicAndStartHeaderCrc()
    {
        var archive = BuildStored7zArchive("movie.mkv", new byte[1024]);
        Assert.True(SevenZipProcessor.TryReadSignatureHeaderTotalSize(archive, out var total));
        Assert.Equal(archive.LongLength, total);

        var badCrc = archive.ToArray();
        badCrc[8] ^= 0xFF;
        Assert.False(SevenZipProcessor.TryReadSignatureHeaderTotalSize(badCrc, out _));

        var badMagic = archive.ToArray();
        badMagic[0] = 0x00;
        Assert.False(SevenZipProcessor.TryReadSignatureHeaderTotalSize(badMagic, out _));
    }

    [Fact]
    public async Task SevenZipProcessorReusesKnownMiddleSizesAndFirstPartPrefix()
    {
        var payload = Enumerable.Range(0, 2100).Select(i => (byte)(i & 0xFF)).ToArray();
        var archive = BuildStored7zArchive("movie.mkv", payload);
        // Split uniformly into 5 volumes: 500, 500, 500, 500, remainder.
        var volumes = SplitArchive(archive, [500, 500, 500, 500, archive.Length - 2000]);
        using var client = new InMemoryVolumeClient(volumes);

        var fileInfos = volumes.Select((bytes, idx) => new FileInfo
        {
            FileName = $"Movie.7z.{idx + 1:D3}",
            First16KB = idx == 0 ? bytes : null,
            FileSize = idx is 0 or 4 ? null : bytes.Length,
            ReleaseDate = DateTimeOffset.UnixEpoch,
            NzbFile = new NzbFile
            {
                Subject = $"Movie.7z.{idx + 1:D3}",
                Segments = { new NzbSegment { MessageId = $"vol-{idx}", Bytes = bytes.Length } },
            },
        }).ToList();

        var processor = new SevenZipProcessor(fileInfos, client, new ConfigManager(), null, CancellationToken.None);
        var result = Assert.IsType<SevenZipProcessor.Result>(
            await processor.ProcessAsync(new InlineProgress<int>(_ => { })));

        var entry = Assert.Single(result.SevenZipFiles);
        Assert.Equal("movie.mkv", entry.PathWithinArchive);
        Assert.Equal(payload.Length, entry.DavMultipartFileMeta.FileParts.Sum(p => p.FilePartByteRange.Count));
        // Only vol-0 and vol-4 sizes were probed; middle vol-1..vol-3 required 0 NNTP calls.
        Assert.Equal(new[] { "vol-0", "vol-4" }, client.SizeProbedIds.Order().ToArray());
        // vol-0 body was served entirely from First16KB without any NNTP body read.
        Assert.DoesNotContain("vol-0", client.BodyFetchedIds);
        Assert.Contains("vol-4", client.BodyFetchedIds);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(600)] // Changes in middle volumes cancel out in the total.
    public async Task SevenZipProcessorResolvesUnknownMiddleSizesAndStreamsExactBytes(int fourthLength)
    {
        var payload = Enumerable.Range(0, 2100).Select(i => (byte)(i & 0xFF)).ToArray();
        var archive = BuildStored7zArchive("movie.mkv", payload);
        var volumes = SplitArchive(archive, [500, 500, 400, fourthLength, archive.Length - 1400 - fourthLength]);
        using var client = new InMemoryVolumeClient(volumes);

        var fileInfos = volumes.Select((bytes, idx) => new FileInfo
        {
            FileName = $"Movie.7z.{idx + 1:D3}",
            First16KB = idx == 0 ? bytes : null,
            FileSize = null,
            ReleaseDate = DateTimeOffset.UnixEpoch,
            NzbFile = new NzbFile
            {
                Subject = $"Movie.7z.{idx + 1:D3}",
                Segments = { new NzbSegment { MessageId = $"vol-{idx}", Bytes = bytes.Length } },
            },
        }).ToList();

        var processor = new SevenZipProcessor(fileInfos, client, new ConfigManager(), null, CancellationToken.None);
        var result = Assert.IsType<SevenZipProcessor.Result>(
            await processor.ProcessAsync(new InlineProgress<int>(_ => { })));

        var entry = Assert.Single(result.SevenZipFiles);
        Assert.Equal("movie.mkv", entry.PathWithinArchive);
        Assert.Equal(payload.Length, entry.DavMultipartFileMeta.FileParts.Sum(p => p.FilePartByteRange.Count));
        Assert.Equal(5, client.SizeProbedIds.Count);
        Assert.Equal(5, client.SizeProbedIds.Distinct().Count());

        var file = new DavMultipartFile { Metadata = entry.DavMultipartFileMeta };
        await using var stream = new DavMultipartFileStream(file, client, 0, null);
        using var actual = new MemoryStream();
        await stream.CopyToAsync(actual);
        Assert.Equal(payload, actual.ToArray());
        stream.Seek(1350, SeekOrigin.Begin);
        var acrossBoundary = new byte[100];
        await stream.ReadExactlyAsync(acrossBoundary);
        Assert.Equal(payload[1350..1450], acrossBoundary);
    }

    // Real 7z archives generated with -m0=Copy -mtm=off -pfixture and
    // -ms=1g or -ms=off. The three inputs are the byte sequences below.
    private const string SolidAesArchive =
        "N3q8ryccAATgMKqCmQEAAAAAAAAiAAAAAAAAAH5mzqOO6DoNViZry9jI5sigYM0FMx7WDmrMD3POnzzE1i5+JhJWGqNHB2SOGtgdhCHh7FZul7l9kBfi2NeeM2yfcrilkZaLmvCf0i+z++XdIAYkt/cVonlAi4oWkze1ed/vU16zLTLEcjXbSDEm1xo26/xMHn3Mhq+ghhRb3SYMkyN9w6XVSlvMo28VR/bbo4PRhCo2fvFpch7n+aHagK+mZ2LpQcHVOXtdRH5Rnp1XN/fysJsOucqY/uisNO5mxp8zmeOOxM3ct5I23h8jBwtF2wpn9FTGdeILyvyXlEMhi9NUV8dAId7umg2ASuZe52By8Z/Ss1kQ46LkAKXxWbu851GWSaWGkXP5bXRvQp5EPin5w48I7ttTtOj1MsRlrTi5hfcAAIEzB64P1TiHWRck0c/kBCuQMyzjAVSuN2mh1Z7S0NCTi7CBjeRPixlu5qL4+Ga9pSqSCd9OgFCihoarYTSBEYjutCVVGiCahqb3v7yjw45IDxACMgd26SKpZu9dMMedTB7i6UgEdSCBmH41x1UyVey9y7c8Xn0AFwaBIAEJeQAHCwEAASMDAQEFXQAQAAAMgIYKAYDUjpsAAA==";
    private const string SeparateAesArchive =
        "N3q8ryccAATcOha/0wEAAAAAAAAjAAAAAAAAAD20OHefQvlCHcIHHlb7ipoM2qIKQ3co5Q1dAbZyjALs5KqqrwVUJw7XjIGwIvVTXJJ2hT9cVvKSYY9pKnF/8ixr5lFzut987yTQQJoUwM7vGOo+bLo88pfH1XYqCuDz0vTPPUgk7dGX0co0jghtZE7c94vudUXga1N5kmYqhMNSU2Ie1kW0z7WSjvXd3fQAv99GSyOTYriwU0UCizF1uUIs9Ym39LG3AKvikzLE5wcWsSHWakLvzQ3IBjqwa9qxDZ0VvGBMSdbPJyT1goWdP9YE0zH/4nAh3wKLH9TLIp2XCpECEa06T0/ife4q4upC15283daE9Mu9SwE6ujHopctruoRpup/Q1a3zPl6JCkJuKZaeiIW+l0wyFNcCi2S8Zur6xhw2RO1926xVpPOvn4HT5fF0AACBMweuT6FPN+pTwggHjKxOyjMoA1SD7h96l2SMbKbGMhdBTUD1lZNE/6UvnAgtAne5/2GsjSYSF1tgiR4WZIC+DfeYqjO3gexWd0mCSdqNOtf/R79ntBjvaAQfnPMPDwoTdQ+b3xu5enBvt7NGbnlhy6Ojy1ydRX16Eok9bpeeX36+yTw1gJBqVHSuUMm6vphF/dH4nrK8mEcu9qDZQiOAABcGgTABCYCjAAcLAQABIwMBAQVdABAAAAyAxgoBqwY2vgAA";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EncryptedSevenZipStreamsOnlyTheRequestedMemberAcrossVolumes(bool solid)
    {
        var archive = Convert.FromBase64String(solid ? SolidAesArchive : SeparateAesArchive);
        var volumes = SplitArchive(archive, [55, 80, 138, archive.Length - 273]);
        using var client = new InMemoryVolumeClient(volumes);
        var infos = volumes.Select((bytes, i) => new FileInfo
        {
            FileName = $"Movie.7z.{i + 1:D3}",
            First16KB = i == 0 ? bytes : null,
            FileSize = bytes.Length,
            ReleaseDate = DateTimeOffset.UnixEpoch,
            NzbFile = new NzbFile
            {
                Subject = $"Movie.7z.{i + 1:D3}",
                Segments = { new NzbSegment { MessageId = $"vol-{i}", Bytes = bytes.Length } },
            }
        }).ToList();
        var progress = new InlineProgress<int>(_ => { });
        var missing = new SevenZipProcessor(infos, client, new ConfigManager(), null, CancellationToken.None);
        await Assert.ThrowsAsync<NzbWebDAV.Exceptions.NonRetryableDownloadException>(
            () => missing.ProcessAsync(progress));

        var processor = new SevenZipProcessor(infos, client, new ConfigManager(), "fixture", CancellationToken.None);
        var result = Assert.IsType<SevenZipProcessor.Result>(await processor.ProcessAsync(progress));
        Assert.Equal(3, result.SevenZipFiles.Count);
        foreach (var (name, size, seed, prefix) in new[]
                 { ("a.nfo", 37, 1, 0), ("b.mkv", 219, 2, 21), ("c.srt", 17, 3, 16) })
        {
            var member = result.SevenZipFiles.Single(f => f.PathWithinArchive == name);
            var serialized = MemoryPack.MemoryPackSerializer.Serialize(member.DavMultipartFileMeta);
            var meta = MemoryPack.MemoryPackSerializer.Deserialize<DavMultipartFile.Meta>(serialized)!;
            var aes = Assert.IsType<AesParams>(meta.AesParams);
            Assert.Equal(solid ? prefix : 0, aes.DecodedPrefixLength);
            Assert.Equal(size, aes.DecodedSize);
            var file = new DavMultipartFile { Metadata = meta };
            await using var stream = new AesDecoderStream(new DavMultipartFileStream(file, client, 0, null), aes);
            var expected = Enumerable.Range(0, size).Select(i => (byte)(i + seed)).ToArray();
            var actual = new byte[size];
            await stream.ReadExactlyAsync(actual);
            Assert.Equal(expected, actual);
            Assert.Equal(-1, stream.ReadByte());
            foreach (var pos in new[] { size - 1, 11, 0, 16, 1, size / 2 })
            {
                stream.Seek(pos - size, SeekOrigin.End);
                var range = new byte[Math.Min(47, size - pos)];
                await stream.ReadExactlyAsync(range);
                Assert.Equal(expected[pos..(pos + range.Length)], range);
            }
        }
    }

    [Fact]
    public async Task MultipartFileStreamServesPrefixFromMemoryBeforeOpeningUnderlyingStream()
    {
        var part0 = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray();
        using var client = new InMemoryVolumeClient([part0]);
        var multipart = new MultipartFile
        {
            FileParts =
            [
                new MultipartFile.FilePart
                {
                    NzbFile = new NzbFile
                    {
                        Subject = "part0",
                        Segments = { new NzbSegment { MessageId = "vol-0", Bytes = part0.Length } },
                    },
                    ByteRange = new LongRange(0, part0.Length),
                },
            ],
        };

        await using var stream = new MultipartFileStream(multipart, client, firstPartPrefix: part0[..32]);
        var head = new byte[32];
        var readHead = await stream.ReadAsync(head);
        Assert.Equal(32, readHead);
        Assert.Equal(part0[..32], head);
        Assert.Empty(client.BodyFetchedIds);

        var tail = new byte[96];
        var readTail = await stream.ReadAsync(tail);
        Assert.Equal(96, readTail);
        Assert.Equal(part0[32..], tail);
        Assert.Single(client.BodyFetchedIds, "vol-0");
    }

    private static byte[] BuildStored7zArchive(string fileName, byte[] payload)
    {
        using var header = new MemoryStream();
        header.WriteByte(0x01); // kHeader
        header.WriteByte(0x04); // kMainStreamsInfo
        header.WriteByte(0x06); // kPackInfo
        Write7zUInt64(header, 0); // PackPos
        Write7zUInt64(header, 1); // NumPackStreams
        header.WriteByte(0x09); // kSize
        Write7zUInt64(header, (ulong)payload.Length);
        header.WriteByte(0x00); // kEnd (PackInfo)

        header.WriteByte(0x07); // kUnpackInfo
        header.WriteByte(0x0B); // kFolder
        Write7zUInt64(header, 1); // NumFolders
        header.WriteByte(0x00); // External = 0
        Write7zUInt64(header, 1); // NumCoders
        header.WriteByte(0x01); // CodecIdSize=1, simple coder
        header.WriteByte(0x00); // Copy codec (CompressionType.None)
        header.WriteByte(0x0C); // kCodersUnpackSize
        Write7zUInt64(header, (ulong)payload.Length);
        header.WriteByte(0x00); // kEnd (UnpackInfo)

        header.WriteByte(0x08); // kSubStreamsInfo
        header.WriteByte(0x00); // kEnd (SubStreamsInfo)
        header.WriteByte(0x00); // kEnd (MainStreamsInfo)

        header.WriteByte(0x05); // kFilesInfo
        Write7zUInt64(header, 1); // NumFiles
        var utf16Name = Encoding.Unicode.GetBytes(fileName + "\0");
        header.WriteByte(0x11); // kName
        Write7zUInt64(header, (ulong)(1 + utf16Name.Length));
        header.WriteByte(0x00); // External = 0
        header.Write(utf16Name);
        header.WriteByte(0x00); // kEnd (FilesInfo)
        header.WriteByte(0x00); // kEnd (Header)

        var headerBytes = header.ToArray();
        var sigHeader = new byte[32];
        byte[] magic = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
        magic.CopyTo(sigHeader, 0);
        sigHeader[6] = 0x00;
        sigHeader[7] = 0x04;
        BinaryPrimitives.WriteUInt64LittleEndian(sigHeader.AsSpan(12, 8), (ulong)payload.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(sigHeader.AsSpan(20, 8), (ulong)headerBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(sigHeader.AsSpan(28, 4), RapidYencSharp.Crc32.Compute(headerBytes, 0));
        BinaryPrimitives.WriteUInt32LittleEndian(sigHeader.AsSpan(8, 4), RapidYencSharp.Crc32.Compute(sigHeader.AsSpan(12, 20), 0));

        return [..sigHeader, ..payload, ..headerBytes];
    }

    private static void Write7zUInt64(Stream s, ulong value)
    {
        if (value < 0x80)
        {
            s.WriteByte((byte)value);
            return;
        }
        if (value < 0x4000)
        {
            s.WriteByte((byte)(0x80 | (value >> 8)));
            s.WriteByte((byte)(value & 0xFF));
            return;
        }
        throw new ArgumentOutOfRangeException(nameof(value));
    }

    private static List<byte[]> SplitArchive(byte[] archive, int[] sizes)
    {
        var result = new List<byte[]>(sizes.Length);
        var offset = 0;
        foreach (var size in sizes)
        {
            result.Add(archive.AsSpan(offset, size).ToArray());
            offset += size;
        }
        Assert.Equal(archive.Length, offset);
        return result;
    }

    private static FileInfo MakeRarFile(string name, string id, byte[]? prefix, long size) => new()
    {
        FileName = name,
        First16KB = prefix,
        FileSize = size,
        IsRar = true,
        ReleaseDate = DateTimeOffset.UnixEpoch,
        NzbFile = new NzbFile
        {
            Subject = name,
            Segments = { new NzbSegment { MessageId = id, Bytes = size } },
        },
    };

    private static NzbFile MakeNzbFile(string subject, int segmentCount, long bytesPerSegment)
    {
        var file = new NzbFile { Subject = subject };
        for (var i = 0; i < segmentCount; i++)
            file.Segments.Add(new NzbSegment { MessageId = $"{subject}-{i}", Bytes = bytesPerSegment });
        return file;
    }

    private sealed class TestFileDesc : FileDesc
    {
        public TestFileDesc(string fileName, ulong fileLength, byte[]? first16Kb = null) : base(default)
        {
            FileName = fileName;
            FileLength = fileLength;
            File16kHash = first16Kb is not null ? MD5.HashData(first16Kb) : new byte[16];
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LazyRarProcessorSkipsSmallLeadingCompanionFileInsidePrefixAndBuildsUniformMap(bool rar5)
    {
        var fixture = new RarPrefixFixture(rar5);
        const int volumeCount = 5;
        const long volSize = 25_000;
        var companionBytes = Enumerable.Repeat((byte)'N', 512).ToArray();
        const string mainName = "The.Social.Reckoning.2026.2160p.mkv";

        var probe0 = fixture.FirstVolumeWithLeadingFiles([("release.nfo", companionBytes)], 20_000, 120_000, mainName: mainName);
        var probe1 = fixture.Volume(20_000, 120_000, first: false, last: false, name: mainName, volumeNumber: 1);
        var probeLast = fixture.Volume(5_000, 120_000, first: false, last: true, name: mainName, volumeNumber: volumeCount - 1);

        var data0 = volSize - probe0.Length;
        var data1 = volSize - probe1.Length;
        const long dataLast = 4_321;
        var totalSize = data0 + data1 * (volumeCount - 2) + dataLast;
        var lastVolSize = probeLast.Length + dataLast;

        var prefix0 = fixture.FirstVolumeWithLeadingFiles([("release.nfo", companionBytes)], data0, totalSize, mainName: mainName);
        var prefix1 = fixture.Volume(data1, totalSize, first: false, last: false, name: mainName, volumeNumber: 1);
        var prefixLast = fixture.Volume(dataLast, totalSize, first: false, last: true, name: mainName, volumeNumber: volumeCount - 1);

        var files = new List<FileInfo>
        {
            MakeRarFile("Movie.part01.rar", "seg-0", prefix0, volSize),
            MakeRarFile("Movie.part02.rar", "seg-1", prefix1, volSize),
            MakeRarFile("Movie.part03.rar", "seg-2", fixture.Volume(data1, totalSize, false, false, name: mainName, volumeNumber: 2), volSize),
            MakeRarFile("Movie.part04.rar", "seg-3", fixture.Volume(data1, totalSize, false, false, name: mainName, volumeNumber: 3), volSize),
            MakeRarFile("Movie.part05.rar", "seg-4", prefixLast, lastVolSize),
        };

        using var client = new StrictNoNetworkClient();
        var processor = new LazyRarProcessor(files, client, new ConfigManager(), password: null, CancellationToken.None);
        var result = Assert.IsType<LazyRarProcessor.Result>(await processor.ProcessAsync());

        Assert.Equal(mainName, result.PathInArchive);
        Assert.NotNull(result.UniformCompleteFileParts);
        Assert.Equal(volumeCount, result.UniformCompleteFileParts.Length);
        Assert.Equal(totalSize, result.UniformCompleteFileParts.Sum(p => p.FilePartByteRange.Count));
        Assert.Equal(prefix0.Length, result.UniformCompleteFileParts[0].FilePartByteRange.StartInclusive);
        var leading = Assert.Single(result.LeadingFiles);
        Assert.Equal("release.nfo", leading.PathInArchive);
        Assert.Equal(companionBytes.Length, leading.TotalFileSize);
        Assert.Equal(companionBytes.Length, leading.Part.FilePartByteRange.Count);

        await using var ctx = new DavDatabaseContext(
            new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite("Data Source=:memory:").Options);
        var dbClient = new DavDatabaseClient(ctx);
        var mount = new DavItem
        {
            Id = Guid.NewGuid(),
            Name = "mount",
            Path = "/mount",
            Type = DavItem.ItemType.Directory,
            SubType = DavItem.ItemSubType.Directory,
            HistoryItemId = Guid.NewGuid(),
        };
        new RarAggregator(dbClient, mount, checkedFullHealth: false, allowCompleteLazyMap: false)
            .UpdateDatabase([result]);

        var names = ctx.Items.Local.Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Equal([mainName, "release.nfo"], names);
    }

    [Fact]
    public async Task LazyRarProcessorScansPastCompanionExceeding16KBSequentiallyWithoutSeekProbes()
    {
        var fixture = new RarPrefixFixture(rar5: true);
        const int volumeCount = 5;
        const long volSize = 200_000;
        var companionBytes = Enumerable.Repeat((byte)'C', 32_800).ToArray();

        var probe0 = fixture.FirstVolumeWithLeadingFiles([("info.nfo", companionBytes)], 100_000, 999_999);
        var probe1 = fixture.Volume(100_000, 999_999, first: false, last: false, volumeNumber: 1);
        var probeLast = fixture.Volume(50_000, 999_999, first: false, last: true, volumeNumber: volumeCount - 1);

        var data0 = volSize - probe0.Length;
        var data1 = volSize - probe1.Length;
        const long dataLast = 42_000;
        var totalSize = data0 + data1 * (volumeCount - 2) + dataLast;
        var lastVolSize = probeLast.Length + dataLast;

        var vol0HeaderAndCompanion = fixture.FirstVolumeWithLeadingFiles([("info.nfo", companionBytes)], data0, totalSize);
        var vol0Full = new byte[volSize];
        vol0HeaderAndCompanion.CopyTo(vol0Full, 0);
        var prefix0First16K = vol0Full[..16_384];
        var prefix1 = fixture.Volume(data1, totalSize, first: false, last: false, volumeNumber: 1);
        var prefixLast = fixture.Volume(dataLast, totalSize, first: false, last: true, volumeNumber: volumeCount - 1);

        var files = new List<FileInfo>
        {
            MakeRarFile("Movie.part01.rar", "vol-0", prefix0First16K, volSize),
            MakeRarFile("Movie.part02.rar", "vol-1", prefix1, volSize),
            MakeRarFile("Movie.part03.rar", "vol-2", fixture.Volume(data1, totalSize, false, false, volumeNumber: 2), volSize),
            MakeRarFile("Movie.part04.rar", "vol-3", fixture.Volume(data1, totalSize, false, false, volumeNumber: 3), volSize),
            MakeRarFile("Movie.part05.rar", "vol-4", prefixLast, lastVolSize),
        };

        using var client = new InMemoryVolumeClient([vol0Full]);
        var processor = new LazyRarProcessor(files, client, new ConfigManager(), password: null, CancellationToken.None);
        var result = Assert.IsType<LazyRarProcessor.Result>(await processor.ProcessAsync());

        Assert.Equal("movie.mkv", result.PathInArchive);
        Assert.NotNull(result.UniformCompleteFileParts);
        Assert.Equal(volumeCount, result.UniformCompleteFileParts.Length);
        Assert.Equal(totalSize, result.UniformCompleteFileParts.Sum(p => p.FilePartByteRange.Count));
        Assert.Equal(vol0HeaderAndCompanion.Length, result.UniformCompleteFileParts[0].FilePartByteRange.StartInclusive);
        Assert.Equal(["vol-0"], client.BodyFetchedIds);
        Assert.Empty(client.SizeProbedIds);
        var leading = Assert.Single(result.LeadingFiles);
        Assert.Equal("info.nfo", leading.PathInArchive);
        Assert.Equal(companionBytes.Length, leading.TotalFileSize);
    }

    [Fact]
    public async Task LazyRarProcessorFallsBackToEagerWhenLeadingFileExceedsBoundedScanWindow()
    {
        var fixture = new RarPrefixFixture(rar5: true);
        const long volSize = 5_000_000;
        const long sampleSize = 3_000_000; // > 2 MiB scan cap
        var header0 = fixture.Volume(sampleSize, sampleSize, first: true, last: true, name: "sample.mkv", volumeNumber: 0);
        var files = new List<FileInfo>
        {
            MakeRarFile("Movie.part01.rar", "seg-0", header0, volSize),
            MakeRarFile("Movie.part02.rar", "seg-1", null, volSize),
            MakeRarFile("Movie.part03.rar", "seg-2", null, volSize),
            MakeRarFile("Movie.part04.rar", "seg-3", null, volSize),
        };

        using var client = new StrictNoNetworkClient();
        var processor = new LazyRarProcessor(files, client, new ConfigManager(), password: null, CancellationToken.None);
        var result = await processor.ProcessAsync();

        Assert.Null(result);
    }

    private sealed class StrictNoNetworkClient : NntpClient
    {
        public override Task<long> GetFileSizeAsync(NzbFile file, CancellationToken ct) =>
            throw new InvalidOperationException("Unexpected GetFileSizeAsync call.");
        public override NzbFileStream GetFileStream(NzbFile file, long fileSize, long readAheadBytes) =>
            throw new InvalidOperationException("Unexpected GetFileStream call.");
        public override Task<UsenetYencHeader> GetYencHeadersAsync(string segmentId, CancellationToken ct) =>
            throw new InvalidOperationException("Unexpected GetYencHeadersAsync call.");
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

    private sealed class InMemoryVolumeClient(List<byte[]> volumes) : NntpClient
    {
        private readonly Dictionary<string, byte[]> _byId = volumes
            .Select((bytes, idx) => (Id: $"vol-{idx}", Bytes: bytes))
            .ToDictionary(x => x.Id, x => x.Bytes);
        private readonly Lock _lock = new();

        public List<string> SizeProbedIds { get; } = [];
        public List<string> BodyFetchedIds { get; } = [];

        public override Task<long> GetFileSizeAsync(NzbFile file, CancellationToken ct)
        {
            var id = file.Segments[0].MessageId;
            lock (_lock) SizeProbedIds.Add(id);
            return Task.FromResult((long)_byId[id].Length);
        }

        public override Task<UsenetYencHeader> GetYencHeadersAsync(string segmentId, CancellationToken ct)
        {
            var bytes = _byId[segmentId];
            return Task.FromResult(new UsenetYencHeader
            {
                FileName = segmentId,
                FileSize = bytes.Length,
                PartOffset = 0,
                PartSize = bytes.Length,
                PartNumber = 1,
                TotalParts = 1,
                LineLength = 128,
            });
        }

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, CancellationToken cancellationToken) =>
            DecodedBodyAsync(segmentId, onConnectionReadyAgain: null, cancellationToken);

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken)
        {
            var id = (string)segmentId;
            lock (_lock) BodyFetchedIds.Add(id);
            var bytes = _byId[id];
            var header = new UsenetYencHeader
            {
                FileName = id,
                FileSize = bytes.Length,
                PartOffset = 0,
                PartSize = bytes.Length,
                PartNumber = 1,
                TotalParts = 1,
                LineLength = 128,
            };
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
            return Task.FromResult(new UsenetDecodedBodyResponse
            {
                ResponseCode = 222,
                ResponseMessage = "OK",
                SegmentId = segmentId,
                Stream = new StaticYencStream(bytes, header),
            });
        }

        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public override void Dispose() { }
    }

    private sealed class StaticYencStream(byte[] bytes, UsenetYencHeader header) : YencStream(Stream.Null)
    {
        private readonly MemoryStream _inner = new(bytes, writable: false);
        public override ValueTask<UsenetYencHeader?> GetYencHeadersAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<UsenetYencHeader?>(header);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
