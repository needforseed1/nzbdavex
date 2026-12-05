using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.SabControllers.RemoveFromHistory;
using NzbWebDAV.Api.SabControllers.RemoveFromQueue;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Par2Recovery.Packets;
using NzbWebDAV.Queue.FileAggregators;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Services;

public class CrossSubsystemReliabilityTests
{
    [Fact]
    public void PreflightSessionRegistry_BeginSessionCancelsSupersededSession()
    {
        var registry = new PreflightSessionRegistry();
        using var first = registry.BeginSession("tok", "movie", "tt1234567");
        Assert.False(first.Token.IsCancellationRequested);

        using var second = registry.BeginSession("tok", "movie", "tt1234567");
        Assert.True(first.Token.IsCancellationRequested);
        Assert.False(second.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task RemoveHistoryItemsAsync_FailedDuplicateDoesNotDeleteOriginalFilesAndHandlesMissingOrDuplicates()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"history-delete-test-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        try
        {
            await using var ctx = new DavDatabaseContext(options);
            await ctx.Database.EnsureCreatedAsync();

            var originalId = Guid.NewGuid();
            var failedDupId = Guid.NewGuid();
            var dirId = Guid.NewGuid();

            ctx.Items.Add(new DavItem
            {
                Id = dirId,
                IdPrefix = dirId.GetFiveLengthPrefix(),
                Name = "Movie.2025",
                Path = "/content/movies/Movie.2025",
                Type = DavItem.ItemType.Directory,
                SubType = DavItem.ItemSubType.Directory,
                HistoryItemId = originalId,
                CreatedAt = DateTime.UtcNow,
            });
            ctx.HistoryItems.AddRange(
                new HistoryItem
                {
                    Id = originalId,
                    CreatedAt = DateTime.Now.AddMinutes(-10),
                    FileName = "Movie.2025.nzb",
                    JobName = "Movie.2025",
                    Category = "movies",
                    DownloadStatus = HistoryItem.DownloadStatusOption.Completed,
                    DownloadDirId = dirId,
                },
                new HistoryItem
                {
                    Id = failedDupId,
                    CreatedAt = DateTime.Now.AddMinutes(-5),
                    FileName = "Movie.2025.nzb",
                    JobName = "Movie.2025",
                    Category = "movies",
                    DownloadStatus = HistoryItem.DownloadStatusOption.Failed,
                    DownloadDirId = dirId,
                });
            await ctx.SaveChangesAsync();

            var dbClient = new DavDatabaseClient(ctx);

            // Deleting the failed duplicate with deleteFiles:true must NOT delete dirId owned by originalId.
            await dbClient.RemoveHistoryItemsAsync([failedDupId], deleteFiles: true);
            await ctx.SaveChangesAsync();

            Assert.True(await ctx.Items.AnyAsync(x => x.Id == dirId));
            Assert.False(await ctx.HistoryItems.AnyAsync(x => x.Id == failedDupId));
            var cleanupRow = await ctx.HistoryCleanupItems.SingleAsync(x => x.Id == failedDupId);
            Assert.False(cleanupRow.DeleteMountedFiles);

            // Re-deleting already-removed IDs, missing IDs, and duplicate IDs must not throw.
            var missingId = Guid.NewGuid();
            await dbClient.RemoveHistoryItemsAsync([failedDupId, missingId, missingId], deleteFiles: false);
            await ctx.SaveChangesAsync();
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task RemoveRequests_SplitCommaSeparatedIdsAndRejectMalformedValuesWith400()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();

        var ctx = new DefaultHttpContext();
        ctx.Request.QueryString = new QueryString($"?value={id1},{id2},{id1}");
        var historyReq = await RemoveFromHistoryRequest.New(ctx);
        Assert.Equal([id1, id2], historyReq.NzoIds);

        var queueReq = await RemoveFromQueueRequest.New(ctx);
        Assert.Equal([id1, id2], queueReq.NzoIds);

        var badCtx = new DefaultHttpContext();
        badCtx.Request.QueryString = new QueryString("?value=not-a-guid");
        await Assert.ThrowsAsync<BadHttpRequestException>(() => RemoveFromHistoryRequest.New(badCtx));
        await Assert.ThrowsAsync<BadHttpRequestException>(() => RemoveFromQueueRequest.New(badCtx));
    }

    [Fact]
    public void FileDesc_DecodesWindows1252HighBytesWithoutCorruptingAsUtf8()
    {
        // Windows-1252 bytes for "Café_über_ø.mkv": 0xE9 = é, 0xFC = ü, 0xF8 = ø.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var nameBytes = Encoding.GetEncoding(1252).GetBytes("Café_über_ø.mkv");
        var paddedLen = (nameBytes.Length + 3) / 4 * 4;
        var body = new byte[56 + paddedLen];
        Buffer.BlockCopy(nameBytes, 0, body, 56, nameBytes.Length);

        var header = new Par2PacketHeader
        {
            Magic = Encoding.ASCII.GetBytes("PAR2\0PKT"),
            PacketLength = (ulong)(64 + body.Length),
            PacketHash = new byte[16],
            RecoverySetID = new byte[16],
            PacketType = Encoding.ASCII.GetBytes(FileDesc.PacketType),
        };
        var packet = new TestableFileDesc(header, body);
        Assert.Equal("Café_über_ø.mkv", packet.FileName);
    }

    [Fact]
    public async Task Aggregators_ShareSubdirectoriesAcrossAggregatorsAndSplitMultipartMkvPaths()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"agg-test-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        try
        {
            await using var ctx = new DavDatabaseContext(options);
            await ctx.Database.EnsureCreatedAsync();

            var mountDir = DavItem.New(
                id: Guid.NewGuid(),
                parent: DavItem.ContentFolder,
                name: "TestRelease",
                fileSize: null,
                type: DavItem.ItemType.Directory,
                subType: DavItem.ItemSubType.Directory,
                releaseDate: null,
                lastHealthCheck: null,
                historyItemId: Guid.NewGuid(),
                fileBlobId: null);
            ctx.Items.Add(mountDir);
            var dbClient = new DavDatabaseClient(ctx);

            var mkvAgg = new MultipartMkvAggregator(dbClient, mountDir, checkedFullHealth: false);
            var mkvAgg2 = new MultipartMkvAggregator(dbClient, mountDir, checkedFullHealth: false);

            mkvAgg.UpdateDatabase([
                new MultipartMkvProcessor.Result
                {
                    Filename = "Subs/part1.mkv",
                    ReleaseDate = DateTimeOffset.UtcNow,
                    Parts = [new DavMultipartFile.FilePart
                    {
                        SegmentIds = ["s1"],
                        SegmentIdByteRange = new LongRange(0, 100),
                        FilePartByteRange = new LongRange(0, 100),
                    }],
                }
            ]);
            mkvAgg2.UpdateDatabase([
                new MultipartMkvProcessor.Result
                {
                    Filename = "Subs/part2.mkv",
                    ReleaseDate = DateTimeOffset.UtcNow,
                    Parts = [new DavMultipartFile.FilePart
                    {
                        SegmentIds = ["s2"],
                        SegmentIdByteRange = new LongRange(0, 100),
                        FilePartByteRange = new LongRange(0, 100),
                    }],
                }
            ]);

            // Avoid writing blob files to /config in test environment; we are
            // asserting the DavItems SQLite unique index and filename splitting.
            ctx.BlobMultipartFiles.Clear();
            await ctx.SaveChangesAsync();

            var subsDirs = await ctx.Items
                .Where(x => x.ParentId == mountDir.Id && x.Name == "Subs")
                .ToListAsync();
            Assert.Single(subsDirs);

            var files = await ctx.Items
                .Where(x => x.ParentId == subsDirs[0].Id)
                .OrderBy(x => x.Name)
                .Select(x => x.Name)
                .ToListAsync();
            Assert.Equal(["part1.mkv", "part2.mkv"], files);
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    private sealed class TestableFileDesc : FileDesc
    {
        public TestableFileDesc(Par2PacketHeader header, byte[] body) : base(header)
        {
            ParseBody(body);
        }
    }
}
