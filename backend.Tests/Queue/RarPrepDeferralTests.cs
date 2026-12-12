using NzbWebDAV.Database.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using static NzbWebDAV.Tests.Queue.SyntheticRarArchiveBuilder;

namespace NzbWebDAV.Tests.Queue;

public class RarPrepDeferralTests
{
    private static string[] VolumeNames(int count) => Enumerable.Range(1, count)
        .Select(n => $"zqxvmpktrnjbcdlh.part{n:D3}.rar")
        .ToArray();

    [Fact]
    public async Task ShuffledObfuscatedSetFetchesThreeVolumesAtImportAndStreamsExactBytes()
    {
        const int count = 335;
        var limits = Enumerable.Repeat(2_048, count - 1).ToArray();
        // Keep the total unchanged while moving the boundary where the RAR5 volume number grows.
        limits[127] += 1_000;
        limits[128] -= 1_000;
        var video = CreateDeterministicBytes(limits.Sum() + 1_500, 82);
        var volumes = BuildMultiVolume(VolumeNames(count), true, [new("Movie.2026.mkv", video)], limits);
        using var client = new SyntheticNntpClient();
        var files = volumes.Select((v, i) => client.AddFile(v.FileName, v.Bytes, 4096, $"vol{i + 1:D3}")).ToArray();
        new Random(82).Shuffle(files);
        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);

        var history = await harness.ImportNzbAsync(client, files);

        Assert.True(history.DownloadStatus == HistoryItem.DownloadStatusOption.Completed, history.FailMessage);
        Assert.Equal(["vol001-0@test.nzb", "vol002-0@test.nzb", "vol335-0@test.nzb"], client.BodyReads.Order());
        var item = Assert.Single(await harness.GetPublishedFilesAsync(history.Id));
        var mapped = await harness.LoadMultipartFileAsync(item);
        Assert.True(mapped.Metadata.IsLazy);
        using var scope = harness.UseBlobStore();
        using var resolver = new LazyRarResolver(client, harness.ConfigManager);
        await using var stream = new DavMultipartFileStream(mapped, client, 0, resolver);
        stream.Seek(video.Length - 128, SeekOrigin.Begin);
        var tail = new byte[128];
        await stream.ReadExactlyAsync(tail);
        Assert.Equal(video[^128..], tail);
        stream.Seek(0, SeekOrigin.Begin);
        var actual = new byte[stream.Length];
        await stream.ReadExactlyAsync(actual);
        Assert.Equal(video, actual);
    }

    [Fact]
    public async Task ConflictingSubjectAndArticleOrderFetchesAllVolumesBeforeImport()
    {
        var movie = CreateDeterministicBytes(13_500, 84);
        var articleNames = Enumerable.Range(1, 5).Select(i => $"Movie.2026.part{i:D3}.rar").ToArray();
        var volumes = BuildMultiVolume(articleNames, true, [new("Movie.2026.mkv", movie)],
            [3_000, 3_000, 3_000, 3_000]);
        using var client = new SyntheticNntpClient();
        var subjects = VolumeNames(5);
        (subjects[0], subjects[1]) = (subjects[1], subjects[0]);
        var files = volumes.Select((v, i) =>
        {
            var article = client.AddFile(v.FileName, v.Bytes, 4096, $"conflict{i}");
            var posted = new NzbFile { Subject = $"\"{subjects[i]}\" yEnc" };
            posted.Segments.AddRange(article.Segments);
            return posted;
        }).ToList();
        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);

        var history = await harness.ImportNzbAsync(client, files);

        Assert.True(history.DownloadStatus == HistoryItem.DownloadStatusOption.Completed, history.FailMessage);
        Assert.All(files, file => Assert.Contains(file.Segments[0].MessageId, client.BodyReads));
        var mapped = await harness.LoadMultipartFileAsync(Assert.Single(await harness.GetPublishedFilesAsync(history.Id)));
        Assert.False(mapped.Metadata.IsLazy);
        await using var stream = new DavMultipartFileStream(mapped, client, 0, null);
        var actual = new byte[stream.Length];
        await stream.ReadExactlyAsync(actual);
        Assert.Equal(movie, actual);
    }

    [Fact]
    public async Task ExtraVideoInFinalVolumeTriggersFullPrepAndPreservesBothVideos()
    {
        var movie = CreateDeterministicBytes(13_500, 83);
        var bonus = CreateDeterministicBytes(1_500, 84);
        var volumes = BuildMultiVolume(VolumeNames(5), true,
            [new("Movie.2026.mkv", movie), new("Bonus.2026.mkv", bonus)], [3_000, 3_000, 3_000, 3_000]);
        using var client = new SyntheticNntpClient();
        var files = volumes.Select((v, i) => client.AddFile(v.FileName, v.Bytes, 4096, $"vol{i}")).ToList();
        await using var harness = await QueueImportHarness.CreateAsync(lazyRarParsing: true);

        var history = await harness.ImportNzbAsync(client, files);

        Assert.True(history.DownloadStatus == HistoryItem.DownloadStatusOption.Completed, history.FailMessage);
        Assert.All(files, file => Assert.Contains(file.Segments[0].MessageId, client.BodyReads));
        var items = await harness.GetPublishedFilesAsync(history.Id);
        Assert.Equal(["Bonus.2026.mkv", "Movie.2026.mkv"], items.Select(i => i.Name));
        foreach (var item in items)
        {
            var mapped = await harness.LoadMultipartFileAsync(item);
            Assert.False(mapped.Metadata.IsLazy);
            await using var stream = new DavMultipartFileStream(mapped, client, 0, null);
            var actual = new byte[stream.Length];
            await stream.ReadExactlyAsync(actual);
            Assert.Equal(item.Name == "Movie.2026.mkv" ? movie : bonus, actual);
        }
    }
}
