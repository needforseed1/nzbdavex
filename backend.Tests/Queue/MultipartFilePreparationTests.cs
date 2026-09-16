using NzbWebDAV.Config;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Queue;
using NzbWebDAV.Queue.FileProcessors;
using FileInfo = NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos.GetFileInfosStep.FileInfo;

namespace NzbWebDAV.Tests.Queue;

public class MultipartFilePreparationTests
{
    [Theory]
    [InlineData("mkv", "001", "003", "Missing")]
    [InlineData("mkv", "001", "1", "Duplicate")]
    [InlineData("7z", "001", "003", "Missing")]
    [InlineData("7z", "001", "1", "Duplicate")]
    public async Task RejectsDefiniteMissingOrDuplicateVolumesBeforeFetchingMetadata(
        string extension, string firstNumber, string secondNumber, string errorText)
    {
        var files = new List<FileInfo>
        {
            File($"release.{extension}.{firstNumber}", "part1") with { FileSize = null },
            File($"release.{extension}.{secondNumber}", "part2") with { FileSize = null },
        };
        // A null client deliberately makes any provider request fail the test.
        BaseProcessor processor = extension == "mkv"
            ? new MultipartMkvProcessor(files, null!, CancellationToken.None)
            : new SevenZipProcessor(files, null!, new ConfigManager(), null, CancellationToken.None);

        var error = await Assert.ThrowsAsync<NonRetryableDownloadException>(() =>
            processor.ProcessAsync(new InlineProgress<int>(_ => { })));

        Assert.Contains(errorText, error.Message);
        Assert.Contains("multipart volume", error.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    public async Task ContiguousSplitVideosPreserveSupportedStartingNumbers(int firstNumber)
    {
        var files = new List<FileInfo>
        {
            File($"release.mkv.{firstNumber + 1:D3}", "second"),
            File($"release.mkv.{firstNumber:D3}", "first"),
        };

        var processor = new MultipartMkvProcessor(files, null!, CancellationToken.None);
        var result = Assert.IsType<MultipartMkvProcessor.Result>(await processor.ProcessAsync());

        Assert.Equal(["first", "second"], result.Parts.SelectMany(part => part.SegmentIds));
        Assert.Equal("release.mkv", result.Filename);
    }

    [Theory]
    [InlineData(-1, 0, 1)]
    [InlineData(-1, 1, 2)]
    [InlineData(0, 1, 2)]
    [InlineData(1, 2, 3)]
    [InlineData(5, 6, 7)]
    public void ContiguousArchivesAndUnnumberedFirstVolumesRetainTheirOrder(int first, int second, int third)
    {
        var files = new[] { Archive(third), Archive(first), Archive(second) };

        var ordered = MultipartVolumeOrder.SortAndValidate(files,
            name => name.EndsWith(".7z") ? -1 : int.Parse(Path.GetExtension(name)[1..]));

        Assert.Equal([first, second, third], ordered.Select(file => int.Parse(file.NzbFile.Segments[0].MessageId)));

        FileInfo Archive(int number) => File(number < 0 ? "archive.7z" : $"archive.7z.{number:D3}", number.ToString());
    }

    [Fact]
    public void StandaloneArchiveNeedsNoNumberedVolumes()
    {
        var archive = File("archive.7z", "article");

        Assert.Same(archive, Assert.Single(MultipartVolumeOrder.SortAndValidate([archive], _ => -1)));
    }

    [Fact]
    public async Task SplitEpisodesProduceSeparateVideosWithTheirOwnOrderedSegments()
    {
        var files = new[]
        {
            File("Show.S01E01.MKV.002", "episode1-part2"),
            File("Show.S01E02.mkv.001", "episode2-part1"),
            File("Show.S01E01.MKV.001", "episode1-part1"),
            File("Show.S01E02.mkv.002", "episode2-part2"),
        };
        var results = new List<MultipartMkvProcessor.Result>();
        foreach (var group in QueueItemProcessor.GroupMultipartFiles(files))
        {
            var processor = new MultipartMkvProcessor(group, null!, CancellationToken.None);
            results.Add(Assert.IsType<MultipartMkvProcessor.Result>(await processor.ProcessAsync()));
        }

        Assert.Equal(2, results.Count);
        Assert.Equal("Show.S01E01.MKV", results[0].Filename);
        Assert.Equal(["episode1-part1", "episode1-part2"], results[0].Parts.SelectMany(part => part.SegmentIds));
        Assert.Equal("Show.S01E02.mkv", results[1].Filename);
        Assert.Equal(["episode2-part1", "episode2-part2"], results[1].Parts.SelectMany(part => part.SegmentIds));
        Assert.All(results, result => Assert.Equal(200, result.Parts.Sum(part => part.FilePartByteRange.Count)));
    }

    [Fact]
    public void SevenZipArchivesAreGroupedByTheirFullBaseName()
    {
        var files = new[]
        {
            File("first.7z.001", "first-1"),
            File("second.7z.001", "second-1"),
            File("FIRST.7Z.002", "first-2"),
            File("standalone.7z", "standalone"),
            File("second.7z.002", "second-2"),
        };

        var groups = QueueItemProcessor.GroupMultipartFiles(files).ToList();

        Assert.Equal(3, groups.Count);
        Assert.Equal(["first-1", "first-2"], groups[0].SelectMany(file => file.NzbFile.GetSegmentIds()));
        Assert.Equal(["second-1", "second-2"], groups[1].SelectMany(file => file.NzbFile.GetSegmentIds()));
        Assert.Equal("standalone.7z", Assert.Single(groups[2]).FileName);
    }

    private static FileInfo File(string filename, string segmentId) => new()
    {
        FileName = filename,
        FileSize = 100,
        ReleaseDate = DateTimeOffset.UnixEpoch,
        NzbFile = new NzbFile
        {
            Subject = filename,
            Segments = { new NzbSegment { MessageId = segmentId, Bytes = 102 } },
        },
    };
}
