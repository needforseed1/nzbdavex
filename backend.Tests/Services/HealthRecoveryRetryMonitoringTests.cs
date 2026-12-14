using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Clients.RadarrSonarr;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Services;
using NzbWebDAV.Utils;
using static NzbWebDAV.Clients.RadarrSonarr.HealthRecoveryArrClient;

namespace NzbWebDAV.Tests.Services;

public class HealthRecoveryRetryMonitoringTests
{
    [Fact]
    public async Task FailedCandidateWaitsForArrThenCompletesDifferentVerifiedRelease()
    {
        await using var fixture = await Fixture.Create();
        fixture.Arr.Add(11, "grabbed", fixture.First);
        fixture.Arr.Add(12, "downloadFailed", fixture.First);
        await fixture.Poll();
        Assert.Equal("Monitoring", fixture.Job.State);
        Assert.Contains("Waiting for Arr", fixture.Job.Message);

        var retry = Guid.NewGuid().ToString();
        fixture.Arr.Add(13, "grabbed", retry);
        fixture.Arr.Add(14, "downloadFolderImported", retry);
        await fixture.Poll();
        Assert.Equal("Attention", fixture.Job.State);
        await fixture.Verify(retry);
        await fixture.Poll();
        Assert.Equal("Replaced", fixture.Job.State);
        Assert.All(fixture.Arr.Requests, request => Assert.StartsWith("GET ", request));
    }

    [Fact]
    public async Task SeasonRetryRequiresEveryEpisodeDownloadToBeVerified()
    {
        await using var fixture = await Fixture.Create(sonarr: true);
        fixture.Arr.Add(11, "grabbed", fixture.First, 12);
        fixture.Arr.Add(12, "downloadFailed", fixture.First, 12);
        var firstEpisode = Guid.NewGuid().ToString();
        var secondEpisode = Guid.NewGuid().ToString();
        fixture.Arr.Add(13, "grabbed", firstEpisode, 12);
        fixture.Arr.Add(14, "downloadFolderImported", firstEpisode, 12);
        await fixture.Verify(firstEpisode);
        await fixture.Poll();
        Assert.NotEqual("Replaced", fixture.Job.State);
        fixture.Arr.Add(15, "grabbed", secondEpisode, 13);
        fixture.Arr.Add(16, "downloadFolderImported", secondEpisode, 13);
        await fixture.Poll();
        Assert.Equal("Attention", fixture.Job.State);
        await fixture.Verify(secondEpisode);
        await fixture.Poll();
        Assert.Equal("Replaced", fixture.Job.State);
    }

    [Fact]
    public async Task RestartCompletesFromDurableReceiptWithoutSabHistory()
    {
        await using var fixture = await Fixture.Create();
        fixture.Arr.Add(11, "grabbed", fixture.First);
        var retry = Guid.NewGuid().ToString();
        fixture.Arr.Add(12, "downloadFailed", fixture.First);
        fixture.Arr.Add(13, "grabbed", retry);
        await fixture.Verify(retry);
        await fixture.Restart();
        fixture.Arr.Add(14, "downloadFolderImported", retry);
        await fixture.Poll();
        Assert.Equal("Replaced", fixture.Job.State);
        Assert.Null(fixture.Job.VerifiedDownloadId);
    }

    [Fact]
    public async Task LocalVerificationFailureWaitsForArrToProcessSabHistory()
    {
        await using var fixture = await Fixture.Create();
        fixture.Arr.Add(11, "grabbed", fixture.First);
        await fixture.RecordLocalFailure();
        await fixture.Poll();
        Assert.Equal("Monitoring", fixture.Job.State);
        Assert.Contains("Waiting for Arr", fixture.Job.Message);
    }

    [Fact]
    public async Task PreRecoveryGrabCannotSupplyAnUnrelatedImport()
    {
        await using var fixture = await Fixture.Create();
        fixture.Arr.Add(11, "grabbed", fixture.First);
        fixture.Arr.Add(12, "downloadFailed", fixture.First);
        var unrelated = Guid.NewGuid().ToString();
        fixture.Arr.Add(9, "grabbed", unrelated);
        fixture.Arr.Add(13, "downloadFolderImported", unrelated);
        await fixture.Verify(unrelated);
        await fixture.Poll();
        Assert.Equal("Attention", fixture.Job.State);
    }

    [Fact]
    public async Task NewerUnverifiedImportCannotBeMaskedByEarlierVerifiedImport()
    {
        await using var fixture = await Fixture.Create();
        fixture.Arr.Add(11, "grabbed", fixture.First);
        fixture.Arr.Add(12, "downloadFolderImported", fixture.First);
        await fixture.Verify(fixture.First);
        var newer = Guid.NewGuid().ToString();
        fixture.Arr.Add(13, "grabbed", newer);
        fixture.Arr.Add(14, "downloadFolderImported", newer);
        await fixture.Poll();
        Assert.Equal("Attention", fixture.Job.State);
    }

    [Fact]
    public async Task IgnoredReplacementDownloadMovesImmediatelyToAttention()
    {
        await using var fixture = await Fixture.Create();
        fixture.Arr.Add(11, "grabbed", fixture.First);
        fixture.Arr.Add(12, "downloadIgnored", fixture.First);
        await fixture.Poll();
        Assert.Equal("Attention", fixture.Job.State);
        Assert.Contains("removed or ignored", fixture.Job.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("clear", "Failed")]
    [InlineData("pending", "Attention")]
    [InlineData("incomplete", "Attention")]
    [InlineData("newGrab", "Attention")]
    public async Task DeletedSeasonImportsAllowManualRetryOnlyAfterDownloadsSettle(string scenario, string expected)
    {
        await using var fixture = await Fixture.Create(sonarr: true);
        fixture.Arr.Missing = true;
        fixture.Arr.Add(11, "grabbed", fixture.First, 12);
        fixture.Arr.Add(12, "downloadFolderImported", fixture.First, 12);
        fixture.Arr.Add(13, "downloadFolderImported", fixture.First, 13);
        fixture.Arr.Add(14, "episodeFileDeleted", "", 12);
        await fixture.Poll();
        Assert.Equal("Attention", fixture.Job.State);
        fixture.Arr.Add(15, "episodeFileDeleted", "", 13);
        if (scenario == "newGrab") fixture.Arr.Add(16, "grabbed", Guid.NewGuid().ToString(), 13);
        fixture.Arr.Queue = scenario switch
        {
            "pending" => """{"totalRecords":1,"records":[{"seriesId":1,"episodeId":13}]}""",
            "incomplete" => """{"totalRecords":1,"records":[]}""",
            _ => """{"totalRecords":1,"records":[{"seriesId":1,"episodeId":14}]}"""
        };
        await fixture.Poll();
        Assert.Equal(expected, fixture.Job.State);
        Assert.Equal(scenario == "clear", HealthRecovery.CanRetry(fixture.Job.State));
        Assert.NotNull(fixture.Job.TargetJson);
    }

    private sealed class Fixture(SqliteConnection connection, DavDatabaseContext db, HttpClient http,
        HealthRecoveryService service, FakeArr arr, HealthRecovery job) : IAsyncDisposable
    {
        public FakeArr Arr => arr;
        public HealthRecovery Job => job;
        public string First => job.DownloadId!;
        public Task Poll() => service.MonitorAsync(db, job, default);
        public async Task Verify(string id)
        {
            db.HealthRecoveryDownloadVerifications.Add(new() { DownloadId = id, VerifiedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            await db.SaveChangesAsync();
        }
        public async Task RecordLocalFailure()
        {
            db.HistoryItems.Add(new() { Id = Guid.Parse(First), FileName = "broken.nzb", JobName = "broken",
                Category = "tv", DownloadStatus = HistoryItem.DownloadStatusOption.Failed });
            await db.SaveChangesAsync();
        }
        public async Task Restart()
        {
            var id = job.DavItemId;
            db.ChangeTracker.Clear();
            job = await db.HealthRecoveries.SingleAsync(x => x.DavItemId == id);
            service.Dispose();
            var client = new HealthRecoveryArrClient(job.ArrHost!, "test", job.ArrKind!, http);
            service = new HealthRecoveryService(new ConfigManager(), () => [client],
                _ => Task.FromResult(new LibraryLinkScanner.ScanResult([], [], null)));
        }
        public static async Task<Fixture> Create(bool sonarr = false)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var target = new Target(1, 7, "/library/old.mkv", "Old.Release", sonarr ? [12, 13] : [],
                sonarr ? [1, 2] : [], 1, JsonSerializer.SerializeToElement(new { id = 7 }),
                JsonSerializer.SerializeToElement(new { id = 1 }), SeasonPack: sonarr);
            target = target with { DeleteBeforeSearch = true, DeletionFiles = [target] };
            var job = new HealthRecovery
            {
                DavItemId = Guid.NewGuid(), ResultId = Guid.NewGuid(), RunId = Guid.NewGuid(),
                SourceNzbId = Guid.NewGuid(), Scope = sonarr ? "SeasonPack" : "Movie", State = "Monitoring",
                TargetJson = JsonSerializer.Serialize(target), ArrHost = "http://arr.test", ArrKind = sonarr ? "Sonarr" : "Radarr",
                DownloadId = Guid.NewGuid().ToString(), HistoryBaseline = 10, SubmittedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            db.HealthRecoveries.Add(job);
            await db.SaveChangesAsync();
            var handler = new FakeArr();
            var http = new HttpClient(handler);
            var client = new HealthRecoveryArrClient(job.ArrHost, "test", job.ArrKind, http);
            var service = new HealthRecoveryService(new ConfigManager(), () => [client],
                _ => Task.FromResult(new LibraryLinkScanner.ScanResult([], [], null)));
            return new(connection, db, http, service, handler, job);
        }
        public async ValueTask DisposeAsync()
        {
            service.Dispose(); http.Dispose(); await db.DisposeAsync(); await connection.DisposeAsync();
        }
    }

    private sealed class FakeArr : HttpMessageHandler
    {
        public bool Missing { get; set; }
        public string Queue { get; set; } = """{"totalRecords":0,"records":[]}""";
        private readonly List<object> _history = [];
        public List<string> Requests { get; } = [];
        public void Add(int id, string eventType, string downloadId, int episodeId = 0) =>
            _history.Add(new { id, eventType, downloadId, episodeId, movieId = 1, seriesId = 1 });
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.Method + " " + request.RequestUri!.PathAndQuery);
            Assert.Equal(HttpMethod.Get, request.Method);
            var body = request.RequestUri.AbsolutePath switch
            {
                "/api/v3/history" => JsonSerializer.Serialize(new { records = _history }),
                "/api/v3/queue" => Queue,
                "/api/v3/episode" when Missing => """[{"id":12,"seasonNumber":1,"episodeFileId":0},{"id":13,"seasonNumber":1,"episodeFileId":0}]""",
                "/api/v3/movie/1" => "{\"id\":1,\"movieFile\":{\"id\":8,\"path\":\"/library/new.mkv\"}}",
                "/api/v3/series/1" => "{\"id\":1}",
                "/api/v3/episodefile" => "[{\"id\":8,\"path\":\"/library/one.mkv\"},{\"id\":9,\"path\":\"/library/two.mkv\"}]",
                "/api/v3/episode" => "[{\"id\":12,\"seasonNumber\":1,\"episodeFileId\":8},{\"id\":13,\"seasonNumber\":1,\"episodeFileId\":9}]",
                _ => throw new InvalidOperationException("Unexpected Arr request " + request.RequestUri),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
