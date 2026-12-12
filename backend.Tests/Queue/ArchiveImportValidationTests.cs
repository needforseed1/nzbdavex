using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Streams;
using static NzbWebDAV.Tests.Queue.SyntheticRarArchiveBuilder;

namespace NzbWebDAV.Tests.Queue;

public class ArchiveImportValidationTests
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task MissingTrailingVolumesCannotEarnFullVerification(bool rar5, int available)
    {
        var volumes = BuildMultiVolume(["Show.part1.rar", "Show.part2.rar", "Show.part3.rar"], rar5,
            [new("Show.S01E01.mkv", new byte[65_000])], [30_000, 30_000]);
        using var client = new SyntheticNntpClient();
        var files = volumes.Take(available)
            .Select((v, i) => client.AddFile(v.FileName, v.Bytes, 16_384, $"volume{i}")).ToList();
        await using var harness = await QueueImportHarness.CreateAsync(true, ensureArticleExistenceCategories: "tv");

        var history = await harness.ImportNzbAsync(client, files);

        Assert.Equal(HistoryItem.DownloadStatusOption.Failed, history.DownloadStatus);
        Assert.Contains("Missing rar volumes", history.FailMessage);
        Assert.Empty(await harness.GetPublishedFilesAsync(history.Id));
        Assert.False(await harness.DbContext.HealthRecoveryDownloadVerifications.AnyAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LazyImportRetainsSubtitlesAndNestedVideoAfterMainPayload(bool rar5, bool split)
    {
        var bonus = CreateDeterministicBytes(3_000, 51);
        var inner = BuildSingleVolume("Extras.rar", rar5, [new("Bonus.mkv", bonus)]);
        EntrySpec[] entries =
        [
            new("Film.mkv", CreateDeterministicBytes(65_000, 52)),
            new("Film.srt", [10, 20, 30]),
            new(inner.FileName, inner.Bytes),
        ];
        List<BuiltVolume> volumes = split
            ? BuildMultiVolume(["Film.part1.rar", "Film.part2.rar"], rar5, entries, [30_000])
            : [BuildSingleVolume("Film.rar", rar5, entries)];
        using var client = new SyntheticNntpClient();
        var files = volumes.Select((v, i) => client.AddFile(v.FileName, v.Bytes, 16_384, $"volume{i}")).ToList();
        await using var harness = await QueueImportHarness.CreateAsync(true);

        var history = await harness.ImportNzbAsync(client, files);

        Assert.True(history.DownloadStatus == HistoryItem.DownloadStatusOption.Completed, history.FailMessage);
        var items = await harness.GetPublishedFilesAsync(history.Id);
        Assert.Equal(["Bonus.mkv", "Film.mkv", "Film.srt"], items.Select(i => i.Name));
        var mapped = await harness.LoadMultipartFileAsync(items[0]);
        await using var stream = new DavMultipartFileStream(mapped, client, 0, null);
        var actual = new byte[stream.Length];
        await stream.ReadExactlyAsync(actual);
        Assert.Equal(bonus, actual);
    }

    [Fact]
    public async Task SameNamedArchiveEntriesCannotBypassBlocklistOrOverwriteExistingSuffix()
    {
        var one = BuildSingleVolume("One.rar", true,
            [new("Movie.mkv", [1]), new("Movie (2).mkv", [2]), new("sample.mkv", [4])]);
        var two = BuildSingleVolume("Two.rar", true, [new("Movie.mkv", [3]), new("sample.mkv", [5])]);
        using var client = new SyntheticNntpClient();
        await using var harness = await QueueImportHarness.CreateAsync(true);
        var history = await harness.ImportNzbAsync(client,
            [client.AddFile(one.FileName, one.Bytes, 4096, "one"), client.AddFile(two.FileName, two.Bytes, 4096, "two")]);

        Assert.True(history.DownloadStatus == HistoryItem.DownloadStatusOption.Completed, history.FailMessage);
        var items = await harness.GetPublishedFilesAsync(history.Id);
        Assert.Equal(["Movie (2).mkv", "Movie (3).mkv", "Movie.mkv"], items.Select(i => i.Name));
    }

    [Theory]
    [InlineData("full", true)]
    [InlineData("sampled", true)]
    [InlineData("full", false)]
    [InlineData("sampled", false)]
    public async Task BlocklistedSourceDoesNotHideMissingArticleInPublishedVideo(string mode, bool rar)
    {
        await using var harness = await QueueImportHarness.CreateAsync(true, ensureArticleExistenceCategories: "tv");
        harness.ConfigManager.UpdateValues(
        [
            new ConfigItem { ConfigName = "api.download-file-blocklist", ConfigValue = "*.rar, *.mkv.*" },
            new ConfigItem { ConfigName = "api.ensure-article-existence-mode", ConfigValue = mode },
        ]);
        using var client = new SyntheticNntpClient();
        var payload = CreateDeterministicBytes(300_000, 72);
        var volume = rar
            ? BuildSingleVolume("Movie.Release.rar", true, [new("Movie.Release.mkv", payload)])
            : new BuiltVolume("Movie.Release.mkv.001", payload);
        var file = client.AddFile(volume.FileName, volume.Bytes, 100_000, "video");
        file.Segments[1] = new NzbSegment { MessageId = "missing@test", Number = 2, Bytes = 100_000 };

        var history = await harness.ImportNzbAsync(client, [file]);

        Assert.Contains("missing@test", client.StatChecks);
        Assert.Equal(HistoryItem.DownloadStatusOption.Failed, history.DownloadStatus);
        Assert.Empty(await harness.GetPublishedFilesAsync(history.Id));
        Assert.False(await harness.DbContext.HealthRecoveryDownloadVerifications.AnyAsync());
    }

    [Theory]
    [InlineData("full")]
    [InlineData("sampled")]
    public async Task NoRequiredArticlesCannotEarnFullVerification(string mode)
    {
        await using var harness = await QueueImportHarness.CreateAsync(true, false, "tv");
        harness.ConfigManager.UpdateValues(
            [new ConfigItem { ConfigName = "api.ensure-article-existence-mode", ConfigValue = mode }]);
        using var client = new SyntheticNntpClient();
        var file = client.AddFile("Movie.srt", [1, 2], 100, "subtitles");

        var history = await harness.ImportNzbAsync(client, [file]);

        Assert.Equal(HistoryItem.DownloadStatusOption.Completed, history.DownloadStatus);
        Assert.Null(Assert.Single(await harness.GetPublishedFilesAsync(history.Id)).LastHealthCheck);
        Assert.False(await harness.DbContext.HealthRecoveryDownloadVerifications.AnyAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyVideoAloneDoesNotMakeAnArchiveImportable(bool nested)
    {
        var archive = BuildSingleVolume("Movie.rar", true, [new("Movie.mkv", [])]);
        if (nested)
            archive = BuildSingleVolume("Outer.rar", true, [new(archive.FileName, archive.Bytes)]);
        using var client = new SyntheticNntpClient();
        await using var harness = await QueueImportHarness.CreateAsync(true);
        var file = client.AddFile(archive.FileName, archive.Bytes, 4096, "empty");

        var history = await harness.ImportNzbAsync(client, [file]);

        Assert.Equal(HistoryItem.DownloadStatusOption.Failed, history.DownloadStatus);
        Assert.Empty(await harness.GetPublishedFilesAsync(history.Id));
    }

    [Fact]
    public async Task ClassicRar4StreamsAcrossR99IntoS00WithoutTreatingLooseFilesAsVolumes()
    {
        var names = new[] { "Movie.rar" }
            .Concat(Enumerable.Range(0, 100).Select(n => $"Movie.r{n:D2}"))
            .Concat(["Movie.s00", "Movie.s01"]).ToArray();
        var payload = CreateDeterministicBytes(103 * 256, 74);
        var volumes = BuildMultiVolume(names, false, [new("Movie.mkv", payload)],
            Enumerable.Repeat(256, names.Length - 1).ToArray());
        using var client = new SyntheticNntpClient();
        var files = volumes.Select((v, i) => client.AddFile(v.FileName, v.Bytes, 4096, $"part{i}")).ToList();
        files.Add(client.AddFile("Other.s00", [1, 2], 4096, "other"));
        await using var harness = await QueueImportHarness.CreateAsync(false);

        var history = await harness.ImportNzbAsync(client, files);

        Assert.True(history.DownloadStatus == HistoryItem.DownloadStatusOption.Completed, history.FailMessage);
        var items = await harness.GetPublishedFilesAsync(history.Id);
        Assert.Contains(items, i => i.Name == "Other.s00" && i.SubType == DavItem.ItemSubType.NzbFile);
        var movie = Assert.Single(items, i => i.Name.EndsWith(".mkv"));
        var mapped = await harness.LoadMultipartFileAsync(movie);
        await using var stream = new DavMultipartFileStream(mapped, client, 0, null);
        using var actual = new MemoryStream();
        await stream.CopyToAsync(actual);
        Assert.Equal(payload, actual.ToArray());
    }
}
