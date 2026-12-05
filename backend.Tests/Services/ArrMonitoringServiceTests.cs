using System.Net;
using System.Text.Json;
using NzbWebDAV.Clients.RadarrSonarr;
using NzbWebDAV.Clients.RadarrSonarr.BaseModels;
using NzbWebDAV.Config;
using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Services;

public class ArrMonitoringServiceTests
{
    [Fact]
    public void SampleRuleDoesNotMatchLongerUnrelatedMessages()
    {
        var unable = Record(1, "warning", "importBlocked", "Unable to determine if file is a sample");
        var exact = Record(2, "warning", "importBlocked", "Sample");
        var filename = Record(3, "warning", "importBlocked", "Show.Sample.mkv was not found in the grabbed release");

        Assert.False(unable.HasStatusMessage("Sample"));
        Assert.True(unable.HasStatusMessage("Unable to determine if file is a sample"));
        Assert.True(exact.HasStatusMessage("Sample"));
        Assert.False(filename.HasStatusMessage("Sample"));
        Assert.True(filename.HasStatusMessage("was not found in the grabbed release"));
    }

    [Fact]
    public async Task RecoveryDownloadUpgradesNonSearchingRuleToBlocklistAndSearch()
    {
        var recoveryId = Guid.NewGuid();
        var normalId = Guid.NewGuid();
        var handler = new FakeArrHandler(
            new ArrQueueStatus { Warnings = true },
            [
                Record(10, "warning", "importBlocked", "No audio tracks detected", recoveryId.ToString()),
                Record(11, "warning", "importBlocked", "No audio tracks detected", normalId.ToString()),
            ]);
        using var http = new HttpClient(handler);
        var client = new ArrClient("http://arr.test", "key", http);
        var config = new ArrConfig
        {
            QueueRules = [new() { Message = "No audio tracks detected", Action = ArrConfig.QueueAction.Remove }],
        };
        var service = new ArrMonitoringService(new ConfigManager(),
            (id, _) => Task.FromResult(id == recoveryId));

        await service.HandleStuckQueueItems(config, client, default);

        Assert.Equal(2, handler.Deletes.Count);
        Assert.Equal("/api/v3/queue/10?removeFromClient=true&blocklist=true&skipRedownload=false", handler.Deletes[0]);
        Assert.Equal("/api/v3/queue/11?removeFromClient=true&blocklist=false&skipRedownload=true", handler.Deletes[1]);
    }

    [Fact]
    public async Task ProcessesErrorStatusAndSkipsHealthyOrInProgressDownloads()
    {
        var handler = new FakeArrHandler(
            new ArrQueueStatus { Warnings = false, UnknownWarnings = false, Errors = true },
            [
                Record(1, "error", "importBlocked", "No files found are eligible for import", Guid.NewGuid().ToString()),
                Record(2, "ok", "importPending", "No files found are eligible for import", Guid.NewGuid().ToString()),
                Record(3, "warning", "downloading", "No files found are eligible for import", Guid.NewGuid().ToString()),
                Record(4, "warning", "importing", "No files found are eligible for import", Guid.NewGuid().ToString()),
            ]);
        using var http = new HttpClient(handler);
        var client = new ArrClient("http://arr.test", "key", http);
        var config = new ArrConfig
        {
            QueueRules = [new() { Message = "No files found are eligible for import", Action = ArrConfig.QueueAction.RemoveAndBlocklist }],
        };
        var service = new ArrMonitoringService(new ConfigManager(), (_, _) => Task.FromResult(false));

        await service.HandleStuckQueueItems(config, client, default);

        var deleted = Assert.Single(handler.Deletes);
        Assert.StartsWith("/api/v3/queue/1?", deleted);
    }

    [Fact]
    public async Task SeasonPackRowsSharingDownloadIdDeleteOnceWithStrongestAction()
    {
        var sharedDownloadId = Guid.NewGuid().ToString();
        var handler = new FakeArrHandler(
            new ArrQueueStatus { Warnings = true },
            [
                Record(21, "warning", "importBlocked", "No audio tracks detected", sharedDownloadId),
                Record(22, "warning", "importBlocked", "No files found are eligible for import", sharedDownloadId),
                Record(23, "warning", "importBlocked", "No audio tracks detected", sharedDownloadId),
            ]);
        using var http = new HttpClient(handler);
        var client = new ArrClient("http://arr.test", "key", http);
        var config = new ArrConfig
        {
            QueueRules =
            [
                new() { Message = "No audio tracks detected", Action = ArrConfig.QueueAction.Remove },
                new() { Message = "No files found are eligible for import", Action = ArrConfig.QueueAction.RemoveAndBlocklistAndSearch },
            ],
        };
        var service = new ArrMonitoringService(new ConfigManager(), (_, _) => Task.FromResult(false));

        await service.HandleStuckQueueItems(config, client, default);

        var deleted = Assert.Single(handler.Deletes);
        Assert.Equal("/api/v3/queue/21?removeFromClient=true&blocklist=true&skipRedownload=false", deleted);
    }

    private static ArrQueueRecord Record(int id, string status, string state, string message, string? downloadId = null) => new()
    {
        Id = id,
        Title = $"Item-{id}",
        Protocol = "usenet",
        DownloadId = downloadId,
        TrackedDownloadStatus = status,
        TrackedDownloadState = state,
        StatusMessages = [new() { Title = "file.mkv", Messages = [message] }],
    };

    private sealed class FakeArrHandler(ArrQueueStatus status, ArrQueueRecord[] records) : HttpMessageHandler
    {
        public List<string> Deletes { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Delete)
            {
                Deletes.Add(request.RequestUri!.PathAndQuery);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
            var body = request.RequestUri!.AbsolutePath switch
            {
                "/api/v3/queue/status" => JsonSerializer.Serialize(status),
                "/api/v3/queue" => JsonSerializer.Serialize(new { records, totalRecords = records.Length }),
                _ => throw new InvalidOperationException("Unexpected request: " + request.RequestUri),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
