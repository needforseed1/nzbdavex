using NzbWebDAV.Database.Models;
using NzbWebDAV.Streams;
using static NzbWebDAV.Tests.Queue.SyntheticRarArchiveBuilder;

namespace NzbWebDAV.Tests.Queue;

public class EagerRarImportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndependentArchivesWithMatchingMemberPathsStaySeparate(bool split)
    {
        var first = CreateDeterministicBytes(9_000, 44);
        var second = CreateDeterministicBytes(11_000, 45);
        List<BuiltVolume> BuildSet(string name, byte[] bytes) => split
            ? BuildMultiVolume([$"{name}.part1.rar", $"{name.ToUpperInvariant()}.part2.rar"],
                true, [new("episode.mkv", bytes)], [5_000])
            : [BuildSingleVolume($"{name}.rar", true, [new("episode.mkv", bytes)])];
        using var client = new SyntheticNntpClient();
        var files = BuildSet("discA", first).Concat(BuildSet("discB", second))
            .Select((v, i) => client.AddFile(v.FileName, v.Bytes, 4_096, $"disc-{i}")).ToList();
        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, files);

        Assert.Equal(HistoryItem.DownloadStatusOption.Completed, history.DownloadStatus);
        var published = await harness.GetPublishedFilesAsync(history.Id);
        Assert.Equal(2, published.Count);
        Assert.Contains(published, f => f.Name == "episode.mkv");
        Assert.Contains(published, f => f.Name == "episode (2).mkv");
        foreach (var file in published)
        {
            var blob = await harness.LoadMultipartFileAsync(file);
            Assert.Equal(file.FileSize == first.Length ? first : second, await ReadAllAsync(blob, client));
        }
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, ".rar")]
    [InlineData(true, ".rar")]
    public async Task ObfuscatedVolumesAreOrderedByHeaderNumbersIncludingRar4EndArchive(bool rar5, string extension)
    {
        var video = CreateDeterministicBytes(65_000, 55);
        var volumes = BuildMultiVolume(["randomA", "randomB", "randomC"], rar5,
            [new("Show.S01E01.mkv", video)], [23_000, 22_000]);
        using var client = new SyntheticNntpClient();
        var files = volumes.Select((v, i) =>
        {
            // RAR4 may store its only usable number after the split payload.
            byte[] bytes = rar5 ? v.Bytes : [..v.Bytes[..^7], ..Header4(0x7B, 0x4008, [(byte)i, 0])];
            return client.AddFile(v.FileName + extension, bytes, 4_096, $"obfuscated-{i}");
        }).Reverse().ToList();
        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: false);
        var history = await harness.ImportNzbAsync(client, files);

        Assert.True(history.DownloadStatus == HistoryItem.DownloadStatusOption.Completed, history.FailMessage);
        var blob = await harness.LoadMultipartFileAsync(Assert.Single(await harness.GetPublishedFilesAsync(history.Id)));
        Assert.Equal(video, await ReadAllAsync(blob, client));
    }

    [Theory]
    [InlineData("readme.nfo")]
    [InlineData("episode.mkv")]
    public async Task CompressedCompanionIsSkippedButCompressedVideoFails(string compressedName)
    {
        var video = CreateDeterministicBytes(9_000, 66);
        var archive = BuildSingleVolume("disc.rar", true,
            [new(compressedName, new byte[64], CompressionMethod: 3), new("Show.S01E01.mkv", video)]);
        using var client = new SyntheticNntpClient();
        var file = client.AddFile(archive.FileName, archive.Bytes, 4_096, "compression");
        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);
        var history = await harness.ImportNzbAsync(client, [file]);
        var published = await harness.GetPublishedFilesAsync(history.Id);

        if (compressedName.EndsWith(".mkv"))
        {
            Assert.Equal(HistoryItem.DownloadStatusOption.Failed, history.DownloadStatus);
            Assert.Contains("compression method m0", history.FailMessage);
            Assert.Empty(published);
            return;
        }

        Assert.Equal(HistoryItem.DownloadStatusOption.Completed, history.DownloadStatus);
        var blob = await harness.LoadMultipartFileAsync(Assert.Single(published));
        Assert.Equal(video, await ReadAllAsync(blob, client));
    }

    [Fact]
    public async Task UnencryptedMemberMissingTenBytesIsNotTreatedAsPadded()
    {
        var volumes = BuildMultiVolume(["disc.part1.rar", "disc.part2.rar"], true,
            [new("Show.S01E01.mkv", new byte[6_010])], [6_000]);
        using var client = new SyntheticNntpClient();
        var first = client.AddFile(volumes[0].FileName, volumes[0].Bytes, 4_096, "short");
        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: false);
        var history = await harness.ImportNzbAsync(client, [first]);
        Assert.Equal(HistoryItem.DownloadStatusOption.Failed, history.DownloadStatus);
        Assert.Empty(await harness.GetPublishedFilesAsync(history.Id));
    }

    private static async Task<byte[]> ReadAllAsync(DavMultipartFile file, SyntheticNntpClient client)
    {
        await using var stream = new DavMultipartFileStream(file, client, readAheadBytes: 0, resolver: null);
        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes);
        return bytes;
    }
}
