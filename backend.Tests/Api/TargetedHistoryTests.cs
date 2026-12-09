using System.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NzbWebDAV.Api.SabControllers.GetHistory;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Queue;
using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Api;

public class TargetedHistoryTests
{
    [Fact]
    public async Task WaitingPollOnlyQueriesRequestedHistoryRow()
    {
        await using var fixture = await Fixture.Create();
        var response = await fixture.Get($"?nzo_ids={Guid.NewGuid()}");
        Assert.Equal(0, response.TotalCount);
        Assert.Empty(response.Slots);
        Assert.Empty(response.Categories);
        AssertTargetedQuery(fixture);
    }

    [Fact]
    public async Task CompletedPollReturnsMatchedJobAndCategoryWithoutGlobalQueries()
    {
        await using var fixture = await Fixture.Create();
        var response = await fixture.Get($"?nzo_ids={fixture.Streaming.Id}");
        var slot = Assert.Single(response.Slots);
        Assert.Equal(fixture.Streaming.Id.ToString(), slot.NzoId);
        Assert.Equal(HistoryItem.DownloadStatusOption.Completed, slot.Status);
        Assert.Equal("Movies", slot.Category);
        Assert.Equal("streaming-movie", slot.DisplayCategory);
        Assert.Equal(1, response.TotalCount);
        Assert.Equal(["streaming-movie"], response.Categories);
        AssertTargetedQuery(fixture);
    }

    [Theory]
    [InlineData("&start=1")]
    [InlineData("&pageSize=0")]
    public async Task EmptyTargetedPageRetainsFilteredCountAndCategory(string paging)
    {
        await using var fixture = await Fixture.Create();
        var response = await fixture.Get($"?nzo_ids={fixture.Streaming.Id}{paging}");
        Assert.Empty(response.Slots);
        Assert.Equal(1, response.TotalCount);
        Assert.Equal(["streaming-movie"], response.Categories);
        AssertTargetedQuery(fixture);
    }

    [Theory]
    [InlineData("Movies", false, 0)]
    [InlineData("streaming-movie", false, 1)]
    [InlineData("Movies", true, 1)]
    [InlineData("TV", true, 0)]
    public async Task TargetedPollPreservesPhysicalAndDisplayCategoryFilters(
        string category, bool streamingKey, int count)
    {
        await using var fixture = await Fixture.Create();
        var response = await fixture.Get($"?nzo_ids={fixture.Streaming.Id}&category={category}", streamingKey);
        Assert.Equal(count, response.TotalCount);
        Assert.Equal(count, response.Slots.Count);
        Assert.Equal(count, response.Categories.Count);
        AssertTargetedQuery(fixture);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrowseAndMultiJobQueriesRetainGlobalCategoryMenu(bool multipleIds)
    {
        await using var fixture = await Fixture.Create();
        var query = multipleIds
            ? $"?nzo_ids={fixture.Streaming.Id},{Guid.NewGuid()}&pageSize=0"
            : "?category=streaming-movie&pageSize=0";
        var response = await fixture.Get(query);
        Assert.Empty(response.Slots);
        Assert.Equal(1, response.TotalCount);
        Assert.Equal(["TV", "streaming-movie"], response.Categories);
        Assert.Contains(fixture.Commands.Reads, sql => sql.Contains("DISTINCT"));
        Assert.DoesNotContain(fixture.Commands.Reads, sql => sql.Contains("FROM \"DavItems\""));
    }

    [Fact]
    public async Task ManifestRemainsAvailableFromCompletedMountedJob()
    {
        await using var fixture = await Fixture.Create();
        var folder = new DavItem
        {
            Id = Guid.NewGuid(), IdPrefix = "abcde", Name = "release", Path = "/content/Movies/release",
            Type = DavItem.ItemType.Directory,
        };
        var file = new DavItem
        {
            Id = Guid.NewGuid(), IdPrefix = "bcdef", Name = "movie.mkv", Path = folder.Path + "/movie.mkv",
            ParentId = folder.Id, Type = DavItem.ItemType.UsenetFile, FileSize = 1234,
        };
        fixture.Db.Items.AddRange(folder, file);
        fixture.Streaming.DownloadDirId = folder.Id;
        await fixture.Db.SaveChangesAsync();
        var response = await fixture.Get($"?nzo_ids={fixture.Streaming.Id}&nzbdav_manifest=1");
        var slot = Assert.Single(response.Slots);
        Assert.NotNull(slot.DownloadPath);
        var manifestFile = Assert.Single(Assert.IsType<CompletedFileManifest>(slot.FileManifest).Files);
        Assert.Equal("movie.mkv", manifestFile.Name);
        Assert.Equal(1234, manifestFile.Size);
        Assert.Single(fixture.Commands.Reads, sql => sql.Contains("FROM \"HistoryItems\""));
        Assert.DoesNotContain(fixture.Commands.Reads, sql => sql.Contains("COUNT(") || sql.Contains("DISTINCT"));
    }

    [Fact]
    public async Task StreamingPollLongPollsUntilItemSettlesAndReturnsCompletedManifest()
    {
        await using var fixture = await Fixture.Create();
        var queuedId = Guid.NewGuid();
        fixture.Db.QueueItems.Add(new QueueItem
        {
            Id = queuedId,
            CreatedAt = DateTime.Now,
            FileName = "movie.nzb",
            JobName = "movie",
            NzbFileSize = 1000,
            TotalSegmentBytes = 1000,
            Category = "Movies",
            Priority = QueueItem.PriorityOption.Normal,
            PostProcessing = QueueItem.PostProcessingOption.None,
            SubmissionSource = "streaming",
        });
        await fixture.Db.SaveChangesAsync();

        var signal = new QueueManager.ItemSettlementSignal();
        var pollTask = fixture.Get(
            $"?nzo_ids={queuedId}&category=Movies&nzbdav_manifest=1",
            streamingKey: true,
            settlementSignal: signal,
            longPollTimeout: TimeSpan.FromSeconds(5));

        await Task.Delay(50);
        Assert.False(pollTask.IsCompleted);

        // Simulate QueueItemProcessor committing the HistoryItem on a separate DbContext and firing onItemCommitted.
        await using (var writer = fixture.CreateContext())
        {
            var folder = new DavItem
            {
                Id = Guid.NewGuid(), IdPrefix = "12345", Name = "movie", Path = "/content/Movies/movie",
                Type = DavItem.ItemType.Directory,
            };
            var file = new DavItem
            {
                Id = Guid.NewGuid(), IdPrefix = "23456", Name = "movie.mkv", Path = folder.Path + "/movie.mkv",
                ParentId = folder.Id, Type = DavItem.ItemType.UsenetFile, FileSize = 4321,
            };
            writer.Items.AddRange(folder, file);
            var q = await writer.QueueItems.SingleAsync(x => x.Id == queuedId);
            writer.QueueItems.Remove(q);
            writer.HistoryItems.Add(new HistoryItem
            {
                Id = queuedId,
                CreatedAt = DateTime.Now,
                FileName = "movie.nzb",
                JobName = "movie",
                Category = "Movies",
                SubmissionSource = "streaming",
                DownloadDirId = folder.Id,
                DownloadStatus = HistoryItem.DownloadStatusOption.Completed,
            });
            await writer.SaveChangesAsync();
        }
        signal.Notify(queuedId);

        var response = await pollTask.WaitAsync(TimeSpan.FromSeconds(2));
        var slot = Assert.Single(response.Slots);
        Assert.Equal(queuedId.ToString(), slot.NzoId);
        Assert.Equal(HistoryItem.DownloadStatusOption.Completed, slot.Status);
        var manifestFile = Assert.Single(Assert.IsType<CompletedFileManifest>(slot.FileManifest).Files);
        Assert.Equal("movie.mkv", manifestFile.Name);
        Assert.Equal(4321, manifestFile.Size);
    }

    [Fact]
    public async Task LongPollSkipsWaitingForUnknownPausedOrNonStreamingPolls()
    {
        await using var fixture = await Fixture.Create();
        var pausedId = Guid.NewGuid();
        var activeId = Guid.NewGuid();
        fixture.Db.QueueItems.AddRange(
            new QueueItem
            {
                Id = pausedId, CreatedAt = DateTime.Now, FileName = "paused.nzb", JobName = "paused",
                NzbFileSize = 1000, TotalSegmentBytes = 1000, Category = "Movies",
                Priority = QueueItem.PriorityOption.Normal, PostProcessing = QueueItem.PostProcessingOption.None,
                PauseUntil = DateTime.Now.AddMinutes(5),
            },
            new QueueItem
            {
                Id = activeId, CreatedAt = DateTime.Now, FileName = "active.nzb", JobName = "active",
                NzbFileSize = 1000, TotalSegmentBytes = 1000, Category = "Movies",
                Priority = QueueItem.PriorityOption.Normal, PostProcessing = QueueItem.PostProcessingOption.None,
            });
        await fixture.Db.SaveChangesAsync();

        var signal = new QueueManager.ItemSettlementSignal();
        var longTimeout = TimeSpan.FromSeconds(10);

        // Unknown ID -> immediate empty.
        var unknown = await fixture.Get($"?nzo_ids={Guid.NewGuid()}", streamingKey: true,
            settlementSignal: signal, longPollTimeout: longTimeout).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Empty(unknown.Slots);

        // Paused item -> immediate empty.
        var paused = await fixture.Get($"?nzo_ids={pausedId}", streamingKey: true,
            settlementSignal: signal, longPollTimeout: longTimeout).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Empty(paused.Slots);

        // Non-streaming Arr poll without nzbdav_manifest -> immediate empty.
        var nonStreaming = await fixture.Get($"?nzo_ids={activeId}", streamingKey: false,
            settlementSignal: signal, longPollTimeout: longTimeout).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Empty(nonStreaming.Slots);
    }

    [Fact]
    public async Task StreamingLongPollReturnsEmptyOnTimeoutAndHonorsCancellation()
    {
        await using var fixture = await Fixture.Create();
        var activeId = Guid.NewGuid();
        fixture.Db.QueueItems.Add(new QueueItem
        {
            Id = activeId, CreatedAt = DateTime.Now, FileName = "slow.nzb", JobName = "slow",
            NzbFileSize = 1000, TotalSegmentBytes = 1000, Category = "Movies",
            Priority = QueueItem.PriorityOption.Normal, PostProcessing = QueueItem.PostProcessingOption.None,
        });
        await fixture.Db.SaveChangesAsync();

        var signal = new QueueManager.ItemSettlementSignal();
        var timedOut = await fixture.Get($"?nzo_ids={activeId}", streamingKey: true,
            settlementSignal: signal, longPollTimeout: TimeSpan.FromMilliseconds(40))
            .WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Empty(timedOut.Slots);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Get($"?nzo_ids={activeId}", streamingKey: true,
                settlementSignal: signal, longPollTimeout: TimeSpan.FromSeconds(10),
                requestAborted: cts.Token));
    }

    private static void AssertTargetedQuery(Fixture fixture)
    {
        var sql = Assert.Single(fixture.Commands.Reads);
        Assert.Contains("FROM \"HistoryItems\"", sql);
        Assert.Contains("WHERE", sql);
        Assert.Contains("\"Id\"", sql);
        Assert.DoesNotContain("COUNT(", sql);
        Assert.DoesNotContain("DISTINCT", sql);
    }

    private sealed class Commands : DbCommandInterceptor
    {
        public List<string> Reads { get; } = [];
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Reads.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class Fixture(SqliteConnection connection, DavDatabaseContext db, Commands commands)
        : IAsyncDisposable
    {
        public DavDatabaseContext Db { get; } = db;
        public Commands Commands { get; } = commands;
        public HistoryItem Streaming { get; } = Item("Movies", "streaming");

        public static async Task<Fixture> Create()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var commands = new Commands();
            var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>()
                .UseSqlite(connection).AddInterceptors(commands).Options);
            await db.Database.EnsureCreatedAsync();
            var fixture = new Fixture(connection, db, commands);
            db.HistoryItems.AddRange(fixture.Streaming, Item("TV", null));
            await db.SaveChangesAsync();
            return fixture;
        }

        public DavDatabaseContext CreateContext() => new(
            new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite(connection).Options);

        public async Task<GetHistoryResponse.HistoryObject> Get(
            string query,
            bool streamingKey = false,
            QueueManager.ItemSettlementSignal? settlementSignal = null,
            TimeSpan? longPollTimeout = null,
            CancellationToken requestAborted = default)
        {
            var config = new ConfigManager();
            config.UpdateValues([new() { ConfigName = "api.key", ConfigValue = "test-key" }]);
            var context = new DefaultHttpContext { RequestAborted = requestAborted };
            context.Request.QueryString = new QueryString(query);
            context.Request.Headers["x-api-key"] = streamingKey ? "streaming:test-key" : "test-key";
            Commands.Reads.Clear();
            return (await new GetHistoryController(context, new DavDatabaseClient(Db), config,
                new ProviderUsageTracker(), settlementSignal: settlementSignal,
                longPollTimeout: longPollTimeout).GetHistoryAsync(new GetHistoryRequest(context, config))).History;
        }

        private static HistoryItem Item(string category, string? source) => new()
        {
            Id = Guid.NewGuid(), CreatedAt = new DateTime(2026, 9, 15), FileName = "release.nzb",
            JobName = "release", Category = category, SubmissionSource = source,
            DownloadStatus = HistoryItem.DownloadStatusOption.Completed,
        };

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
