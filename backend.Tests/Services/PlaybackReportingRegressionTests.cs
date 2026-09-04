using NzbWebDAV.Api.Controllers.GetPlaybackSessions;
using NzbWebDAV.Clients.Plex;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models.Metrics;
using NzbWebDAV.Services;
using NzbWebDAV.Services.Plex;

namespace NzbWebDAV.Tests;

public class PlaybackReportingRegressionTests
{
    [Theory]
    [InlineData(2_000, 20_000, true)]
    [InlineData(20_000, 1_000, false)]
    public void ConfirmedProgressOnlyClearsItsOwnFragment(int confirmedWait, int unknownWait, bool expectedRisk)
    {
        ReadSession Row(long start, string? impact, int wait) => new()
        {
            Id = Guid.NewGuid(), Path = "/content/movie", ClientUserAgent = "rclone/v1.75",
            StartedAt = start, EndedAt = start + 60_000, DurationMs = 60_000,
            BytesServed = 10_000_000, RequestCount = 1,
            PlexPlaybackImpact = impact, UpstreamStalls = 1,
            UpstreamWaitWallMs = wait, MaxUpstreamWaitWallMs = wait,
            TotalUpstreamStallMs = wait, MaxUpstreamStallMs = wait,
        };
        var providers = new Dictionary<string, UsenetProviderConfig.ConnectionDetails>();
        var good = PlaybackHistory.BuildSession(Row(1_000_000, "progress-continued", confirmedWait), providers);
        var bad = PlaybackHistory.BuildSession(Row(1_070_000, null, unknownWait), providers);
        Assert.Equal(expectedRisk, bad.Issues.Contains("stalled"));
        var play = Assert.Single(PlaybackHistory.GroupIntoPlays([good, bad]));
        Assert.Equal(expectedRisk, play.Issues.Contains("stalled"));
    }

    [Fact]
    public void LongReadMustRetainBufferingEvidenceFromItsBeginning()
    {
        using var client = new PlexClient();
        var config = new ConfigManager();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var registry = new ActiveReadRegistry(() => DateTimeOffset.FromUnixTimeMilliseconds(now));
        var readId = registry.GetOrCreate("/movie", "rclone", "movie", 100_000_000);
        registry.MarkRequestStarted(readId, null, "rclone/v1.75");
        var monitor = new PlexReadAttributionMonitor(config, client, new PlexPathResolver(config), registry);
        var id = Guid.NewGuid();
        var server = new PlexServerInfo("Plex", "1", "server");
        var session = new PlexSessionObservation
        {
            SessionKey = "session", SessionId = "session", State = "playing",
            ViewOffsetMs = 10_000, MediaPartPath = $"/mount/.ids/{id}",
        };
        monitor.RecordSessions([session], server, now);
        monitor.RecordSessions([session with { State = "buffering" }], server, now + 2_000);
        monitor.RecordSessions([session with { ViewOffsetMs = 12_000 }], server, now + 4_000);
        PlaybackWaitWindow[] waits = [new(now + 1_000, now + 3_000)];
        Assert.Equal("buffering-observed", monitor.Match(now, now + 4_000, id, "rclone/v1.75", waits)?.PlaybackImpact);
        monitor.RecordSessions([session with { ViewOffsetMs = 1_900_000 }], server, now + 1_900_000);
        Assert.Equal("buffering-observed", monitor.Match(now, now + 1_900_000, id, "rclone/v1.75", waits)?.PlaybackImpact);
        // Pruning and recording run separately; observations survive that handoff.
        registry.DrainAll();
        monitor.RecordSessions([session], server, now + 1_902_000);
        Assert.Equal("buffering-observed", monitor.Match(now, now + 1_902_000, id, "rclone/v1.75", waits)?.PlaybackImpact);
        monitor.ReleaseRead(readId);
        monitor.RecordSessions([session], server, now + 1_904_000);
        Assert.Null(monitor.Match(now, now + 1_904_000, id, "rclone/v1.75", waits)?.PlaybackImpact);
    }
}
