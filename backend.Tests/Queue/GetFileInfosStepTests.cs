using System.Security.Cryptography;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Par2Recovery.Packets;
using NzbWebDAV.Queue.DeobfuscationSteps._1.FetchFirstSegment;
using NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;

namespace NzbWebDAV.Tests.Queue;

public class GetFileInfosStepTests
{
    [Fact]
    public void OverlappingSizeWindowsUseExactSizeAndNameRegardlessOfOrder()
    {
        var prefix = new byte[16 * 1024];
        var results = GetFileInfosStep.GetFileInfos(
            [FileWithPrefix(prefix, 100_000, exactSize: 99_000), FileWithPrefix(prefix, 100_000, "alpha.mkv")],
            [new TestFileDesc(prefix, "alpha.mkv", 98_000), new TestFileDesc(prefix, "beta.mkv", 99_000)]);

        Assert.Equal(["beta.mkv", "alpha.mkv"], results.Select(file => file.FileName));
        Assert.Equal(new long?[] { 99_000, 98_000 }, results.Select(file => file.FileSize));
    }

    [Fact]
    public void AmbiguousPrefixFallsBackToArticleMetadata()
    {
        var prefix = new byte[16 * 1024];
        var result = Assert.Single(GetFileInfosStep.GetFileInfos(
            [FileWithPrefix(prefix, 100_000, "original.mkv")],
            [new TestFileDesc(prefix, "alpha.mkv", 98_000), new TestFileDesc(prefix, "beta.mkv", 99_000)]));

        Assert.Equal("original.mkv", result.FileName);
        Assert.Null(result.FileSize);
    }

    [Fact]
    public void SingleDescriptorCannotBeReusedForAnotherFileWithTheSamePrefix()
    {
        var prefix = new byte[16 * 1024];
        var results = GetFileInfosStep.GetFileInfos(
            [FileWithPrefix(prefix, 100_000, "other.mkv"), FileWithPrefix(prefix, 100_000, "movie.mkv")],
            [new TestFileDesc(prefix, "movie.mkv", 98_000)]);

        Assert.Equal(["other.mkv", "movie.mkv"], results.Select(file => file.FileName));
        Assert.Equal(new long?[] { null, 98_000 }, results.Select(file => file.FileSize));
    }

    [Fact]
    public void SharedPrefixesMatchDescriptorsBySizeRegardlessOfNzbOrder()
    {
        var prefix = new byte[16 * 1024];
        var files = new List<FetchFirstSegmentsStep.NzbFileWithFirstSegment>
        {
            FileWithPrefix(prefix, 200_000),
            FileWithPrefix(prefix, 100_000),
        };
        var descriptors = new List<FileDesc>
        {
            new TestFileDesc(prefix, "small.mkv", 98_000),
            new TestFileDesc(prefix, "large.mkv", 196_000),
        };

        var results = GetFileInfosStep.GetFileInfos(files, descriptors);

        Assert.Equal(["large.mkv", "small.mkv"], results.Select(file => file.FileName));
        Assert.Equal(new long?[] { 196_000, 98_000 }, results.Select(file => file.FileSize));
    }

    [Fact]
    public void UnmatchedSizeDoesNotConsumeDescriptorNeededByLaterFile()
    {
        var prefix = new byte[16 * 1024];
        var files = new List<FetchFirstSegmentsStep.NzbFileWithFirstSegment>
        {
            FileWithPrefix(prefix, 400_000),
            FileWithPrefix(prefix, 100_000),
        };
        var descriptors = new List<FileDesc>
        {
            new TestFileDesc(prefix, "small.mkv", 98_000),
            new TestFileDesc(prefix, "large.mkv", 196_000),
        };

        var results = GetFileInfosStep.GetFileInfos(files, descriptors);

        Assert.Null(results[0].FileSize);
        Assert.Equal("small.mkv", results[1].FileName);
        Assert.Equal(98_000, results[1].FileSize);
    }

    private static FetchFirstSegmentsStep.NzbFileWithFirstSegment FileWithPrefix(
        byte[] prefix, long encodedSize, string subject = "obfuscated", long? exactSize = null) => new()
    {
        NzbFile = new NzbFile
        {
            Subject = subject,
            Segments = { new NzbSegment { MessageId = "article", Bytes = encodedSize } },
        },
        Header = null,
        First16KB = prefix,
        KnownFileSize = exactSize,
        MissingFirstSegment = false,
        ReleaseDate = DateTimeOffset.UnixEpoch,
    };

    private sealed class TestFileDesc : FileDesc
    {
        public TestFileDesc(byte[] prefix, string filename, ulong size) : base(default)
        {
            File16kHash = MD5.HashData(prefix);
            FileName = filename;
            FileLength = size;
        }
    }

    [Theory]
    [InlineData(new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00 }, "rar3")]
    [InlineData(new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00 }, "rar5")]
    public void RarMagicReportsKeyDerivationFormat(byte[] prefix, string expected)
    {
        var file = new FetchFirstSegmentsStep.NzbFileWithFirstSegment
        {
            NzbFile = new NzbFile { Subject = "archive.part001.rar" },
            Header = null,
            First16KB = prefix,
            MissingFirstSegment = false,
            ReleaseDate = DateTimeOffset.UnixEpoch,
        };

        Assert.Equal(expected, file.GetRarFormat());
    }

    [Fact]
    public void RarMagicPrefersUsableHeaderVolumeNameOverMkvSubject()
    {
        var selected = GetFileInfosStep.SelectFilename(
            par2FileName: null,
            subjectFileName: "The.Sopranos.S01E11.mkv",
            headerFileName: "obfuscated.part001.rar",
            isRar: true);

        Assert.Equal("obfuscated.part001.rar", selected);
    }

    [Fact]
    public void RarMagicRecognizesExtendedLegacyNamesOnlyForRarPayloads()
    {
        Assert.Equal("movie.s00", GetFileInfosStep.SelectFilename(null, "movie.mkv", "movie.s00", true));
        Assert.Equal("movie.mkv", GetFileInfosStep.SelectFilename(null, "movie.mkv", "movie.s00", false));
    }

    [Fact]
    public void RarMagicKeepsPar2PriorityAmongUsableRarNames()
    {
        var selected = GetFileInfosStep.SelectFilename(
            par2FileName: "restored.part001.rar",
            subjectFileName: "subject.part001.rar",
            headerFileName: "header.part001.rar",
            isRar: true);

        Assert.Equal("restored.part001.rar", selected);
    }

    [Fact]
    public void RarMagicRetainsExistingFallbackWhenNoRarNameExists()
    {
        var selected = GetFileInfosStep.SelectFilename(
            par2FileName: null,
            subjectFileName: "The.Sopranos.S01E11.mkv",
            headerFileName: "obfuscated.001",
            isRar: true);

        Assert.Equal("The.Sopranos.S01E11.mkv", selected);
    }

    [Fact]
    public void NonRarPayloadRetainsNormalFilenamePriority()
    {
        var selected = GetFileInfosStep.SelectFilename(
            par2FileName: null,
            subjectFileName: "video.mkv",
            headerFileName: "misleading.part001.rar",
            isRar: false);

        Assert.Equal("video.mkv", selected);
    }
}
