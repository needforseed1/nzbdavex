using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.SabControllers.GetHistory;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Tests.Api;

public class CompletedFileManifestTests
{
    [Theory]
    [InlineData("", false)]
    [InlineData("?nzbdav_manifest=1", false)]
    [InlineData("?nzo_ids=11111111-1111-1111-1111-111111111111", false)]
    [InlineData("?nzbdav_manifest=2&nzo_ids=11111111-1111-1111-1111-111111111111", false)]
    [InlineData("?nzbdav_manifest=1&nzo_ids=11111111-1111-1111-1111-111111111111", true)]
    [InlineData("?nzbdav_manifest=1&nzo_ids=11111111-1111-1111-1111-111111111111,22222222-2222-2222-2222-222222222222", false)]
    public void RequiresOptInAndOneTargetJob(string query, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString(query);
        Assert.Equal(expected, new GetHistoryRequest(context, new ConfigManager()).IncludeFileManifest);
    }

    [Fact]
    public async Task ReturnsNestedFilesWithStablePathsWithoutLeakingOtherMounts()
    {
        await using var db = await TestDb.Create();
        var folder = Folder("/content/streaming-series/Show %_ [2026]");
        var episode = File(folder.Path + "/Season 1/S01E01 #?.mkv", 1234);
        var nestedFolder = Folder(folder.Path + "/Season 1");
        db.Items.AddRange(folder, episode, nestedFolder,
            File(folder.Path + " extra/not-this.mkv", 10),
            File("/content/other/movie.mkv", 20));
        await db.SaveChangesAsync();
        var result = await CompletedFileManifest.BuildAsync(Completed(folder), folder, db.Items, default);
        var file = Assert.Single(result!.Files);
        Assert.Equal("Season 1/S01E01 #?.mkv", file.Name);
        Assert.Equal(1234, file.Size);
        var id = episode.Id.ToString();
        Assert.Equal("/.ids/" + string.Join("/", id.Take(5)) + "/" + id, file.WebdavPath);
        var json = JsonSerializer.Serialize(result);
        Assert.Contains("\"version\":1", json);
        Assert.Contains("\"complete\":true", json);
        Assert.DoesNotContain("/content/", json);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task UncompletedAndFailedJobsCannotAdvertiseFiles(int status)
    {
        // A non-queryable source proves the gate does not even attempt discovery.
        var folder = Folder("/content/movie/release");
        var job = Completed(folder);
        job.DownloadStatus = (HistoryItem.DownloadStatusOption)status;
        Assert.Null(await CompletedFileManifest.BuildAsync(job, folder, null!, default));
        Assert.Null(await CompletedFileManifest.BuildAsync(Completed(folder), null, null!, default));
        Assert.Null(await CompletedFileManifest.BuildAsync(Completed(folder), Folder(folder.Path), null!, default));
    }

    [Fact]
    public async Task EmptyUnknownSizeAndOversizeManifestsFallBackWithoutPartialResults()
    {
        await using var db = await TestDb.Create();
        var folder = Folder("/content/movie/release");
        var job = Completed(folder);
        Assert.Null(await CompletedFileManifest.BuildAsync(job, folder, db.Items, default));
        var unknown = File(folder.Path + "/unknown.mkv", null);
        db.Items.Add(unknown);
        await db.SaveChangesAsync();
        Assert.Null(await CompletedFileManifest.BuildAsync(job, folder, db.Items, default));
        db.Items.Remove(unknown);
        db.Items.AddRange(Enumerable.Range(0, CompletedFileManifest.MaximumFiles + 1)
            .Select(i => File(folder.Path + $"/{i:D4}.mkv", 10)));
        await db.SaveChangesAsync();
        Assert.Null(await CompletedFileManifest.BuildAsync(job, folder, db.Items, default));
    }

    [Fact]
    public void ExtensionIsAbsentFromLegacyHistorySerialization() =>
        Assert.DoesNotContain("nzbdav_manifest", JsonSerializer.Serialize(new GetHistoryResponse.HistorySlot()));

    private static HistoryItem Completed(DavItem folder) => new()
    {
        Id = Guid.NewGuid(), DownloadDirId = folder.Id,
        DownloadStatus = HistoryItem.DownloadStatusOption.Completed,
    };

    private static DavItem Folder(string path) => new()
    {
        Id = Guid.NewGuid(), IdPrefix = "test", Name = path.Split('/').Last(), Path = path,
        Type = DavItem.ItemType.Directory,
    };

    private static DavItem File(string path, long? size) => new()
    {
        Id = Guid.NewGuid(), IdPrefix = "test", Name = path.Split('/').Last(), Path = path,
        Type = DavItem.ItemType.UsenetFile, SubType = DavItem.ItemSubType.NzbFile, FileSize = size,
    };

    private sealed class TestDb(SqliteConnection connection) : DbContext(
        new DbContextOptionsBuilder<TestDb>().UseSqlite(connection).Options)
    {
        public DbSet<DavItem> Items => Set<DavItem>();
        public static async Task<TestDb> Create()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new TestDb(connection);
            await db.Database.EnsureCreatedAsync();
            return db;
        }
        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
