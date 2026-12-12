using System.Security.Cryptography;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Par2Recovery.Packets;
using NzbWebDAV.Queue;
using NzbWebDAV.Queue.DeobfuscationSteps._1.FetchFirstSegment;
using NzbWebDAV.Queue.DeobfuscationSteps._2.GetPar2FileDescriptors;
using NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;
using NzbWebDAV.Queue.FileProcessors;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Queue;

public class PrepOptimizationTests
{
    private static readonly byte[] Rar5Magic = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00, 0x00, 0x00];

    [Fact]
    public void IdentifiesContiguousPartRarArchiveAndDefersMiddleVolumes()
    {
        var files = new List<NzbFile>
        {
            MakeFile("\"Movie.2025.part01.rar\"", 10, 1000),
            MakeFile("\"Movie.2025.part02.rar\"", 10, 1000),
            MakeFile("\"Movie.2025.part03.rar\"", 10, 1000),
            MakeFile("\"Movie.2025.part04.rar\"", 10, 1000),
            MakeFile("\"Movie.2025.part05.rar\"", 10, 1000),
            MakeFile("\"Movie.2025.par2\"", 1, 500),
            MakeFile("\"Movie.2025.nfo\"", 1, 500),
        };

        var plan = LazyRarProcessor.PlanFirstSegmentFetches(files, ["*.nfo", "*.par2"]);
        var deferred = plan.DeferredVolumes;

        Assert.Same(files[0], plan.OrderedVolumes[0]);
        // Keeps vol[0], vol[1], and vol[n-1] for header verification; defers vol[2..n-2].
        Assert.Equal(2, deferred.Count);
        Assert.DoesNotContain(files[0], deferred);
        Assert.DoesNotContain(files[1], deferred);
        Assert.Contains(files[2], deferred);
        Assert.Contains(files[3], deferred);
        Assert.DoesNotContain(files[4], deferred);
    }

    [Fact]
    public void IdentifiesLegacyRarArchiveAndDefersMiddleRxxVolumes()
    {
        var files = new List<NzbFile>
        {
            MakeFile("\"Show.S01E01.r03\"", 10, 1000),
            MakeFile("\"Show.S01E01.r01\"", 10, 1000),
            MakeFile("\"Show.S01E01.rar\"", 10, 1000),
            MakeFile("\"Show.S01E01.r02\"", 10, 1000),
            MakeFile("\"Show.S01E01.r00\"", 10, 1000),
        };

        var plan = LazyRarProcessor.PlanFirstSegmentFetches(files, []);
        var deferred = plan.DeferredVolumes;

        Assert.Same(files[2], plan.OrderedVolumes[0]);
        // Keeps .rar (0), .r00 (1), and .r03 (n-1); defers .r01 and .r02.
        Assert.Equal(2, deferred.Count);
        Assert.DoesNotContain(files[2], deferred);
        Assert.DoesNotContain(files[4], deferred);
        Assert.Contains(files[1], deferred);
        Assert.Contains(files[3], deferred);
        Assert.DoesNotContain(files[0], deferred);
    }

    [Fact]
    public void RejectsDeferralWhenUnnumberedOrGappedOrMultiArchive()
    {
        var obfuscated = new List<NzbFile>
        {
            MakeFile("\"Movie.part01.rar\"", 10, 1000),
            MakeFile("\"Movie.part02.rar\"", 10, 1000),
            MakeFile("\"a8f91c2d4e6b7019f3a2\"", 10, 1000),
        };
        Assert.Equal("unrecognized-subject", LazyRarProcessor.PlanFirstSegmentFetches(obfuscated, []).Reason);

        var gapped = new List<NzbFile>
        {
            MakeFile("\"Movie.part01.rar\"", 10, 1000),
            MakeFile("\"Movie.part03.rar\"", 10, 1000),
        };
        Assert.Equal("gap-or-duplicate", LazyRarProcessor.PlanFirstSegmentFetches(gapped, []).Reason);

        var multiArchive = new List<NzbFile>
        {
            MakeFile("\"Ep1.part01.rar\"", 10, 1000),
            MakeFile("\"Ep1.part02.rar\"", 10, 1000),
            MakeFile("\"Ep2.part01.rar\"", 10, 1000),
            MakeFile("\"Ep2.part02.rar\"", 10, 1000),
        };
        Assert.Equal("mixed-archives", LazyRarProcessor.PlanFirstSegmentFetches(multiArchive, []).Reason);
    }

    [Theory]
    [InlineData("part02.rar", "part03.rar", "part04.rar", "part05.rar")]
    [InlineData("part01.rar", "part02.rar", "part2.rar", "part03.rar")]
    [InlineData("r00", "r01", "r02", "r03")]
    [InlineData("rar", "r00", "r01", "s00")]
    [InlineData("rar", "r00", "r01", "part03.rar")]
    public void AmbiguousNumberingNeverSkipsProbes(params string[] suffixes)
    {
        var files = suffixes.Select(s => MakeFile($"\"qxz.{s}\"", 1, 1000)).ToArray();
        Assert.Empty(LazyRarProcessor.PlanFirstSegmentFetches(files, []).DeferredVolumes);
    }

    [Fact]
    public void ObfuscatedClassicSetContinuesAcrossR99AndStillFetchesCompanions()
    {
        const string prefix = "b082fa0beaa644d3aa01045d5b8d0b36";
        var files = new[] { "rar" }
            .Concat(Enumerable.Range(0, 100).Select(n => $"r{n:D2}"))
            .Concat(["s00", "s01", "nfo", "par2"])
            .Select(s => MakeFile($"\"{prefix}.{s}\"", 1, 1000)).Reverse().ToList();

        var deferred = LazyRarProcessor.PlanFirstSegmentFetches(files, []).DeferredVolumes;
        var selected = FetchFirstSegmentsStep.SelectFilesForPrep(files, [], deferred);
        Assert.Equal([".nfo", ".par2", ".r00", ".rar", ".s01"],
            selected.Select(f => Path.GetExtension(f.GetSubjectFileName())).Order());
    }

    [Fact]
    public void DeferredRarVolumesInheritRarFormatAndPar2LengthByFilename()
    {
        var vol1 = MakeFile("\"Movie.part01.rar\"", 10, 1000);
        var vol2 = MakeFile("\"Movie.part02.rar\"", 10, 1000);
        var releaseDate = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        var segments = new List<FetchFirstSegmentsStep.NzbFileWithFirstSegment>
        {
            new()
            {
                NzbFile = vol1,
                First16KB = Rar5Magic,
                Header = null,
                MissingFirstSegment = false,
                ReleaseDate = releaseDate,
            },
            new()
            {
                NzbFile = vol2,
                First16KB = null,
                Header = null,
                MissingFirstSegment = true,
                DeferredRarVolume = true,
                ReleaseDate = DateTimeOffset.UtcNow,
            },
        };

        var par2Descs = new List<FileDesc>
        {
            new TestFileDesc("Movie.part02.rar", 9800),
        };

        var infos = GetFileInfosStep.GetFileInfos(segments, par2Descs);

        Assert.Equal(2, infos.Count);
        Assert.True(infos[1].IsRar);
        Assert.Equal("rar5", infos[1].RarFormat);
        Assert.Equal(9800, infos[1].FileSize);
        Assert.Equal(releaseDate, infos[1].ReleaseDate);
    }

    [Fact]
    public void DeferredRarVolumesWithObfuscatedSubjectBasenameMatchPar2BySequence()
    {
        var vol1 = MakeFile("\"i71147636t2t9nzGg6127o.part001.rar\"", 10, 1000);
        var vol2 = MakeFile("\"i71147636t2t9nzGg6127o.part002.rar\"", 10, 1000);
        var vol3 = MakeFile("\"i71147636t2t9nzGg6127o.part003.rar\"", 10, 1000);
        var releaseDate = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        var segments = new List<FetchFirstSegmentsStep.NzbFileWithFirstSegment>
        {
            new()
            {
                NzbFile = vol1,
                First16KB = Rar5Magic,
                Header = null,
                MissingFirstSegment = false,
                ReleaseDate = releaseDate,
            },
            new()
            {
                NzbFile = vol2,
                First16KB = null,
                Header = null,
                MissingFirstSegment = true,
                DeferredRarVolume = true,
                ReleaseDate = DateTimeOffset.UtcNow,
            },
            new()
            {
                NzbFile = vol3,
                First16KB = null,
                Header = null,
                MissingFirstSegment = true,
                DeferredRarVolume = true,
                ReleaseDate = DateTimeOffset.UtcNow,
            },
        };

        var par2Descs = new List<FileDesc>
        {
            new TestFileDesc("Terminator.Genisys.part001.rar", 9800, Rar5Magic),
            new TestFileDesc("Terminator.Genisys.part002.rar", 9800),
            new TestFileDesc("Terminator.Genisys.part003.rar", 9700),
        };

        var infos = GetFileInfosStep.GetFileInfos(segments, par2Descs);

        Assert.Equal(
            ["Terminator.Genisys.part001.rar", "Terminator.Genisys.part002.rar", "Terminator.Genisys.part003.rar"],
            infos.Select(i => i.FileName));
        Assert.Equal(new long?[] { 9800, 9800, 9700 }, infos.Select(i => i.FileSize));
        Assert.All(infos, i => Assert.True(i.IsRar));
    }

    [Fact]
    public void DirectVideoPreProbedKnownFileSizePopulatesFileInfo()
    {
        var mkv = MakeFile("\"Movie.2025.mkv\"", 100, 750_000);
        var segments = new List<FetchFirstSegmentsStep.NzbFileWithFirstSegment>
        {
            new()
            {
                NzbFile = mkv,
                First16KB = [0x1A, 0x45, 0xDF, 0xA3],
                Header = null,
                MissingFirstSegment = false,
                KnownFileSize = 73_500_000,
                ReleaseDate = DateTimeOffset.UtcNow,
            },
        };

        var infos = GetFileInfosStep.GetFileInfos(segments, []);

        Assert.Single(infos);
        Assert.Equal(73_500_000, infos[0].FileSize);
    }

    [Fact]
    public void SkipsOversizedPar2ForSingleCleanNamedVideoAndFetchesWhenNeeded()
    {
        var singleMkv = new List<FetchFirstSegmentsStep.NzbFileWithFirstSegment>
        {
            new()
            {
                NzbFile = MakeFile("\"Movie.2025.2160p.mkv\"", 500, 750_000),
                First16KB = [0x1A, 0x45, 0xDF, 0xA3],
                Header = null,
                MissingFirstSegment = false,
                ReleaseDate = DateTimeOffset.UtcNow,
            },
        };
        Assert.False(GetPar2FileDescriptorsStep.ShouldFetchOversizedPar2Index(singleMkv));

        var withRar = new List<FetchFirstSegmentsStep.NzbFileWithFirstSegment>
        {
            new()
            {
                NzbFile = MakeFile("\"Movie.part01.rar\"", 50, 750_000),
                First16KB = Rar5Magic,
                Header = null,
                MissingFirstSegment = false,
                ReleaseDate = DateTimeOffset.UtcNow,
            },
        };
        Assert.True(GetPar2FileDescriptorsStep.ShouldFetchOversizedPar2Index(withRar));

        var withObfuscated = new List<FetchFirstSegmentsStep.NzbFileWithFirstSegment>
        {
            new()
            {
                NzbFile = MakeFile("\"f4c89a01b2e73d65109a\"", 500, 750_000),
                First16KB = [0x1A, 0x45, 0xDF, 0xA3],
                Header = null,
                MissingFirstSegment = false,
                ReleaseDate = DateTimeOffset.UtcNow,
            },
        };
        Assert.True(GetPar2FileDescriptorsStep.ShouldFetchOversizedPar2Index(withObfuscated));
    }

    [Fact]
    public void SampledHealthPlanIncludesExtraEpisodeTailSegmentsWithoutDuplicates()
    {
        var required = Enumerable.Range(0, 1000).Select(i => $"segment-{i}").ToList();
        var extraTails = new[] { "segment-249", "segment-499", "segment-749", "segment-999" };

        var plan = QueueItemProcessor.SelectSampledHealthSegmentIds(
            required, 128, alreadyVerifiedIds: null, extraRequiredSegmentIds: extraTails);

        // segment-999 is already in the 128-article stride; the 3 interior tails are added.
        Assert.Contains("segment-249", plan.RemainingToCheck);
        Assert.Contains("segment-499", plan.RemainingToCheck);
        Assert.Contains("segment-749", plan.RemainingToCheck);
        Assert.Equal(1, plan.RemainingToCheck.Count(id => id == "segment-999"));
        Assert.False(plan.CoversAllRequired);
    }

    [Fact]
    public void RejectsMediaFileWhoseFirst16KbDisagreesWithUniquePar2Checksum()
    {
        var validPrefix = new byte[16 * 1024];
        validPrefix[0] = 0x1A;
        validPrefix[1] = 0x45;
        var corruptPrefix = (byte[])validPrefix.Clone();
        corruptPrefix[42] = 0xFF;

        var mkv = MakeFile("\"Movie.2025.mkv\"", 10, 50_000);
        var segments = new List<FetchFirstSegmentsStep.NzbFileWithFirstSegment>
        {
            new()
            {
                NzbFile = mkv,
                First16KB = corruptPrefix,
                Header = new UsenetYencHeader
                {
                    FileName = "Movie.2025.mkv",
                    LineLength = 128,
                    PartNumber = 1,
                    TotalParts = 10,
                    PartOffset = 0,
                    PartSize = 48_000,
                    FileSize = 480_000,
                },
                MissingFirstSegment = false,
                ReleaseDate = DateTimeOffset.UtcNow,
            },
        };
        var par2Descs = new List<FileDesc>
        {
            new TestFileDesc("Movie.2025.mkv", 480_000, validPrefix),
        };

        var ex = Assert.Throws<NonRetryableDownloadException>(() =>
            GetFileInfosStep.GetFileInfos(segments, par2Descs));
        Assert.Contains("PAR2 checksum", ex.Message);

        // Matching prefix passes cleanly.
        segments[0] = new FetchFirstSegmentsStep.NzbFileWithFirstSegment
        {
            NzbFile = mkv,
            First16KB = validPrefix,
            Header = segments[0].Header,
            MissingFirstSegment = false,
            ReleaseDate = segments[0].ReleaseDate,
        };
        var ok = GetFileInfosStep.GetFileInfos(segments, par2Descs);
        Assert.Single(ok);
        Assert.Equal(480_000, ok[0].FileSize);
    }

    [Fact]
    public async Task SeededHotSegmentCacheServesPlaybackWithoutInnerFetch()
    {
        using var inner = new CachedRarImportTests.VolumeClient(new());
        using var cache = new HotSegmentCacheNntpClient(inner, maxBytes: 4 * 1024 * 1024);
        using var wrapper = new WrappingNntpClient(cache);
        IHotSegmentCacheSeeder seeder = wrapper;

        var payload = Enumerable.Range(0, 1024).Select(i => (byte)(i & 0xFF)).ToArray();
        var header = new UsenetYencHeader
        {
            FileName = "movie.mkv",
            LineLength = 128,
            PartNumber = 1,
            TotalParts = 1,
            PartOffset = 0,
            PartSize = payload.Length,
            FileSize = payload.Length,
        };
        seeder.Seed("seg-0", header, payload);
        Assert.True(seeder.Contains("seg-0"));

        using var cts = ContextualCancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        cts.SetContext(new DownloadPriorityContext { Priority = SemaphorePriority.High });
        var response = await wrapper.DecodedBodyAsync("seg-0", cts.Token);
        await using var stream = response.Stream;
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);

        Assert.Empty(inner.BodyReads);
        Assert.Equal(payload, ms.ToArray());
    }

    private static NzbFile MakeFile(string subject, int segmentCount, long bytesPerSegment)
    {
        var file = new NzbFile { Subject = subject };
        for (var i = 0; i < segmentCount; i++)
            file.Segments.Add(new NzbSegment { Bytes = bytesPerSegment, MessageId = $"{subject}-seg-{i}" });
        return file;
    }

    private sealed class TestFileDesc : FileDesc
    {
        public TestFileDesc(string filename, ulong size, byte[]? prefix = null) : base(default)
        {
            File16kHash = prefix is not null ? MD5.HashData(prefix) : new byte[16];
            FileName = filename;
            FileLength = size;
        }
    }
}
