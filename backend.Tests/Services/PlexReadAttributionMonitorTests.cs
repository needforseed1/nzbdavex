using System.Net;
using NzbWebDAV.Clients.Plex;
using NzbWebDAV.Config;
using NzbWebDAV.Services;
using NzbWebDAV.Services.Plex;

namespace NzbWebDAV.Tests.Services;

public class PlexReadAttributionMonitorTests
{
    [Theory]
    [InlineData("/")]
    [InlineData("/status/sessions")]
    public async Task TransportTimeoutMarksDisconnectedAndTheNextPollRecovers(string failurePath)
    {
        var config = EnabledConfig();
        var failNext = false;
        using var client = new PlexClient(new PollHandler((request, _) =>
        {
            if (failNext && request.RequestUri!.AbsolutePath == failurePath)
            {
                failNext = false;
                // HttpClient reports its own timeout as cancellation even
                // though the caller's cancellation token remains active.
                return Task.FromException<HttpResponseMessage>(new TaskCanceledException(
                    "Plex poll timed out.", new TimeoutException()));
            }
            return Task.FromResult(EmptyPlexResponse());
        }));
        using var monitor = new PlexReadAttributionMonitor(config, client, new PlexPathResolver(config));
        using var stopping = new CancellationTokenSource();

        if (failurePath == "/status/sessions")
        {
            await monitor.PollOnceAsync(stopping.Token);
            Assert.True(monitor.GetStatus().Connected);
        }
        failNext = true;

        await monitor.PollOnceAsync(stopping.Token);

        Assert.False(stopping.IsCancellationRequested);
        Assert.True(monitor.GetStatus().Enabled);
        Assert.False(monitor.GetStatus().Connected);
        Assert.Equal("Plex poll timed out.", monitor.GetStatus().LastError);

        await monitor.PollOnceAsync(stopping.Token);

        Assert.True(monitor.GetStatus().Connected);
        Assert.Null(monitor.GetStatus().LastError);
        Assert.NotNull(monitor.GetStatus().LastSuccessfulPollAt);
    }

    [Fact]
    public async Task HostCancellationEscapesWithoutBeingReportedAsAPlexFailure()
    {
        var config = EnabledConfig();
        using var stopping = new CancellationTokenSource();
        using var client = new PlexClient(new PollHandler((_, cancellationToken) =>
        {
            stopping.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(cancellationToken);
        }));
        using var monitor = new PlexReadAttributionMonitor(config, client, new PlexPathResolver(config));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => monitor.PollOnceAsync(stopping.Token));

        Assert.True(stopping.IsCancellationRequested);
        Assert.Null(monitor.GetStatus().LastError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplacingALibraryLinkAttributesSubsequentPlaybackToItsNewTarget(bool strm)
    {
        var directory = Directory.CreateTempSubdirectory("nzbdavex-plex-attribution-");
        var mediaPath = Path.Combine(directory.FullName, strm ? "movie.strm" : "movie.mkv");
        var oldId = Guid.NewGuid();
        var newId = Guid.NewGuid();
        try
        {
            void WriteTarget(Guid id)
            {
                var target = $"/mount/.ids/{id}";
                if (strm)
                    File.WriteAllText(mediaPath, $"http://nzbdav{target}");
                else
                    File.CreateSymbolicLink(mediaPath, target);
            }

            WriteTarget(oldId);
            using var client = new PlexClient();
            using var monitor = CreateMonitor(client);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var server = new PlexServerInfo("Plex", "1", "server");
            var session = new PlexSessionObservation
            {
                SessionKey = "session", State = "playing", MediaPartPath = mediaPath,
            };
            monitor.RecordSessions([session], server, now);
            Assert.NotNull(monitor.MatchLive(oldId, "rclone/v1.75", now));

            File.Delete(mediaPath);
            WriteTarget(newId);
            var replacedAt = now + 20_000;
            monitor.RecordSessions([session], server, replacedAt);

            Assert.NotNull(monitor.MatchLive(newId, "rclone/v1.75", replacedAt));
            Assert.Null(monitor.MatchLive(oldId, "rclone/v1.75", replacedAt));
            Assert.Equal("exact-path", monitor.Match(
                replacedAt, replacedAt + 1_000, newId, "rclone/v1.75")?.Confidence);
            Assert.Null(monitor.Match(replacedAt, replacedAt + 1_000, oldId, "rclone/v1.75"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("library.update.section", "Updating Movies", null, "library-scan")]
    [InlineData("library.scan", "Scanning library", null, "library-scan")]
    [InlineData("media.analyze", "Detecting intros", null, "intro-detection")]
    [InlineData("media.analyze", "Detecting credits", null, "credits-detection")]
    [InlineData("media.generate.bif", "Generating video previews", null, "thumbnail-generation")]
    [InlineData("media.analyze", "Analyzing loudness", null, "loudness-analysis")]
    [InlineData("butler", "Butler tasks", "DeepMediaAnalysis", "deep-media-analysis")]
    [InlineData("butler.task", "Database backup", null, null)]
    public void ClassifiesOnlyUsefulReadPurposes(
        string type,
        string title,
        string? subtitle,
        string? expected)
    {
        var activity = new PlexActivityObservation
        {
            Key = "activity",
            Type = type,
            Title = title,
            Subtitle = subtitle,
        };

        Assert.Equal(expected, PlexReadAttributionMonitor.ClassifyActivity(activity));
    }

    [Fact]
    public void ExactMediaIdentityAttributesTheExistingRcloneRead()
    {
        var davItemId = Guid.NewGuid();
        using var client = new PlexClient();
        var monitor = CreateMonitor(client);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        monitor.RecordSessions(
        [
            new PlexSessionObservation
            {
                SessionKey = "session-key",
                SessionId = "session-id",
                State = "playing",
                MediaPartPath = $"/mount/.ids/{davItemId}",
                RatingKey = "42",
                Product = "Plex Web",
                PlayerVersion = "4.160.0",
                Platform = "Chrome",
                PlayerTitle = "Chrome",
                IsTranscode = true,
            },
        ], new PlexServerInfo("Plex", "1", "server"), now);

        var attribution = monitor.Match(
            now - 1_000,
            now + 1_000,
            davItemId,
            "rclone/v1.70");

        Assert.NotNull(attribution);
        Assert.Equal("playback", attribution.Purpose);
        Assert.Equal("exact-path", attribution.Confidence);
        Assert.Equal("Plex Web 4.160.0", attribution.Product);
        Assert.Equal("42", attribution.RatingKey);
        Assert.True(attribution.IsTranscode);
        Assert.Null(monitor.Match(
            now - 1_000,
            now + 1_000,
            davItemId,
            "Infuse/8"));
    }

    [Fact]
    public void BackgroundActivityIsClearlyTimeOnly()
    {
        using var client = new PlexClient();
        var monitor = CreateMonitor(client);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        monitor.RecordActivities(
        [
            new PlexActivityObservation
            {
                Key = "intro-job",
                Type = "media.analyze",
                Title = "Detecting intros",
                Subtitle = "TV Shows",
            },
        ], new PlexServerInfo("Plex", "1", "server"), now);

        var attribution = monitor.Match(
            now - 500,
            now + 500,
            Guid.NewGuid(),
            "rclone/v1.70");

        Assert.NotNull(attribution);
        Assert.Equal("intro-detection", attribution.Purpose);
        Assert.Equal("time-only", attribution.Confidence);
        Assert.Equal("Detecting intros · TV Shows", attribution.Detail);
    }

    [Fact]
    public void SimultaneousBackgroundJobsRemainUnattributed()
    {
        using var client = new PlexClient();
        var monitor = CreateMonitor(client);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        monitor.RecordActivities(
        [
            new PlexActivityObservation
            {
                Key = "scan-one",
                Type = "library.update.section",
                Title = "Scanning Movies",
            },
            new PlexActivityObservation
            {
                Key = "scan-two",
                Type = "library.update.section",
                Title = "Scanning TV Shows",
            },
        ], new PlexServerInfo("Plex", "1", "server"), now);

        Assert.Null(monitor.Match(
            now - 500,
            now + 500,
            Guid.NewGuid(),
            "rclone/v1.70"));
    }

    [Fact]
    public void LongPausedStateWinsOverBriefPlayingState()
    {
        var davItemId = Guid.NewGuid();
        using var client = new PlexClient();
        var monitor = CreateMonitor(client);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var session = new PlexSessionObservation
        {
            SessionKey = "session-key",
            SessionId = "session-id",
            State = "playing",
            MediaPartPath = $"/mount/.ids/{davItemId}",
        };
        monitor.RecordSessions(
            [session],
            new PlexServerInfo("Plex", "1", "server"),
            now);
        for (var index = 1; index <= 4; index++)
            monitor.RecordSessions(
                [session with { State = "paused" }],
                new PlexServerInfo("Plex", "1", "server"),
                now + index * 2_000);

        var attribution = monitor.Match(
            now,
            now + 8_000,
            davItemId,
            "rclone/v1.70");

        Assert.NotNull(attribution);
        Assert.Equal("paused", attribution.Purpose);
        Assert.Equal("exact-path", attribution.Confidence);
    }

    [Fact]
    public void ExplicitBufferingDuringAnUpstreamWaitIsRetainedAsCompactImpact()
    {
        var davItemId = Guid.NewGuid();
        using var client = new PlexClient();
        var monitor = CreateMonitor(client);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var session = new PlexSessionObservation
        {
            SessionKey = "session-key",
            SessionId = "session-id",
            State = "playing",
            ViewOffsetMs = 10_000,
            MediaPartPath = $"/mount/.ids/{davItemId}",
        };
        monitor.RecordSessions([session], new PlexServerInfo("Plex", "1", "server"), now);
        monitor.RecordSessions(
            [session with { State = "buffering" }],
            new PlexServerInfo("Plex", "1", "server"),
            now + 2_000);
        monitor.RecordSessions(
            [session with { ViewOffsetMs = 12_000 }],
            new PlexServerInfo("Plex", "1", "server"),
            now + 4_000);

        var attribution = monitor.Match(
            now,
            now + 4_000,
            davItemId,
            "rclone/v1.70",
            [new PlaybackWaitWindow(now + 1_000, now + 3_000)]);

        Assert.NotNull(attribution);
        Assert.Equal("playback", attribution.Purpose);
        Assert.Equal("buffering-observed", attribution.PlaybackImpact);
    }

    [Fact]
    public void StartupPrebufferingDoesNotClaimPlaybackWasInterrupted()
    {
        var davItemId = Guid.NewGuid();
        using var client = new PlexClient();
        var monitor = CreateMonitor(client);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var session = new PlexSessionObservation
        {
            SessionKey = "session-key",
            SessionId = "session-id",
            State = "buffering",
            ViewOffsetMs = 0,
            MediaPartPath = $"/mount/.ids/{davItemId}",
        };
        monitor.RecordSessions([session], new PlexServerInfo("Plex", "1", "server"), now);
        monitor.RecordSessions(
            [session with { State = "playing", ViewOffsetMs = 1_000 }],
            new PlexServerInfo("Plex", "1", "server"),
            now + 2_000);

        var attribution = monitor.Match(
            now,
            now + 2_000,
            davItemId,
            "rclone/v1.70",
            [new PlaybackWaitWindow(now, now + 2_000)]);

        Assert.NotNull(attribution);
        Assert.Null(attribution.PlaybackImpact);
    }

    [Fact]
    public void PlayingProgressThatStopsDuringAWaitAndResumesIsRetained()
    {
        var davItemId = Guid.NewGuid();
        using var client = new PlexClient();
        var monitor = CreateMonitor(client);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var session = new PlexSessionObservation
        {
            SessionKey = "session-key",
            SessionId = "session-id",
            State = "playing",
            ViewOffsetMs = 20_000,
            MediaPartPath = $"/mount/.ids/{davItemId}",
        };
        for (var index = 0; index <= 3; index++)
            monitor.RecordSessions(
                [session],
                new PlexServerInfo("Plex", "1", "server"),
                now + index * 2_000);
        monitor.RecordSessions(
            [session with { ViewOffsetMs = 23_000 }],
            new PlexServerInfo("Plex", "1", "server"),
            now + 8_000);

        var attribution = monitor.Match(
            now,
            now + 8_000,
            davItemId,
            "rclone/v1.70",
            [new PlaybackWaitWindow(now, now + 4_000)]);

        Assert.Equal("progress-stalled", attribution?.PlaybackImpact);
    }

    [Fact]
    public void ProgressAcrossEveryMaterialWaitIsRetainedAsContinued()
    {
        var davItemId = Guid.NewGuid();
        using var client = new PlexClient();
        var monitor = CreateMonitor(client);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var session = new PlexSessionObservation
        {
            SessionKey = "session-key",
            SessionId = "session-id",
            State = "playing",
            MediaPartPath = $"/mount/.ids/{davItemId}",
        };
        for (var index = 0; index <= 4; index++)
            monitor.RecordSessions(
                [session with { ViewOffsetMs = index * 2_000 }],
                new PlexServerInfo("Plex", "1", "server"),
                now + index * 2_000);

        var attribution = monitor.Match(
            now,
            now + 8_000,
            davItemId,
            "rclone/v1.70",
            [new PlaybackWaitWindow(now + 2_000, now + 6_000)]);

        Assert.Equal("progress-continued", attribution?.PlaybackImpact);
    }

    [Fact]
    public void TimeOnlyPausedSessionDoesNotClaimUnrelatedMountReads()
    {
        using var client = new PlexClient();
        var monitor = CreateMonitor(client);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        monitor.RecordSessions(
        [
            new PlexSessionObservation
            {
                SessionKey = "paused-session",
                State = "paused",
                MediaPartPath = null,
                Title = "Supergirl",
            },
        ], new PlexServerInfo("Plex", "1", "server"), now);

        Assert.Null(monitor.Match(
            now - 500,
            now + 500,
            Guid.NewGuid(),
            "rclone/v1.70"));
    }

    [Fact]
    public void TimeOnlyPlayingSessionCanStillBeProbablePlayback()
    {
        using var client = new PlexClient();
        var monitor = CreateMonitor(client);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        monitor.RecordSessions(
        [
            new PlexSessionObservation
            {
                SessionKey = "playing-session",
                State = "playing",
                MediaPartPath = null,
                Title = "Farscape",
            },
        ], new PlexServerInfo("Plex", "1", "server"), now);

        var attribution = monitor.Match(
            now - 500,
            now + 500,
            Guid.NewGuid(),
            "rclone/v1.70");

        Assert.NotNull(attribution);
        Assert.Equal("playback", attribution.Purpose);
        Assert.Equal("time-only", attribution.Confidence);
    }

    [Fact]
    public void MultipleExactPathSessionsPreservePlaybackWithoutConflictingPlayerAttribution()
    {
        var davItemId = Guid.NewGuid();
        using var client = new PlexClient();
        var monitor = CreateMonitor(client);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var server = new PlexServerInfo("Plex", "1", "server");
        var firstViewer = new PlexSessionObservation
        {
            SessionKey = "session-one",
            PlayerMachineIdentifier = "player-one",
            Product = "Plex for Apple TV",
            PlayerTitle = "Living Room",
            Platform = "tvOS",
            RatingKey = "42",
            Title = "Example",
            State = "playing",
            MediaPartPath = $"/mount/.ids/{davItemId}",
        };
        var secondViewer = firstViewer with
        {
            SessionKey = "session-two",
            PlayerMachineIdentifier = "player-two",
            Product = "Plex Web",
            PlayerTitle = "Chrome",
            Platform = "Chrome",
        };
        monitor.RecordSessions([firstViewer, secondViewer], server, now);

        var shared = monitor.Match(now - 500, now + 500, davItemId, "rclone/v1.70");
        Assert.NotNull(shared);
        Assert.Equal("playback", shared.Purpose);
        Assert.Equal("exact-path", shared.Confidence);
        Assert.Null(shared.Product);
        Assert.Null(shared.Player);
        Assert.Null(shared.Platform);
        Assert.Null(shared.PlaybackImpact);
        Assert.Equal("42", shared.RatingKey);

        // Same player switching SessionKey (e.g., audio/subtitle/transcode change)
        // keeps its player identity.
        var switchedAt = now + 60_000;
        monitor.RecordSessions([firstViewer], server, switchedAt);
        monitor.RecordSessions(
            [firstViewer with { SessionKey = "session-three", IsTranscode = true }],
            server,
            switchedAt + 2_000);
        var switched = monitor.Match(switchedAt, switchedAt + 2_000, davItemId, "rclone/v1.70");
        Assert.NotNull(switched);
        Assert.Equal("playback", switched.Purpose);
        Assert.Equal("exact-path", switched.Confidence);
        Assert.Equal("Plex for Apple TV", switched.Product);
        Assert.Equal("Living Room", switched.Player);
        Assert.True(switched.IsTranscode);
        Assert.Null(switched.PlaybackImpact);
    }

    [Fact]
    public void LiveAttributionRequiresFreshExactPlaybackAndTracksStateChanges()
    {
        using var client = new PlexClient();
        var monitor = CreateMonitor(client);
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var server = new PlexServerInfo("Plex", "1", "server");
        var session = new PlexSessionObservation
        {
            SessionKey = "one",
            PlayerMachineIdentifier = "player-one",
            Product = "Plex Web",
            State = "playing",
            MediaPartPath = $"/mount/.ids/{id}",
        };
        monitor.RecordSessions([session], server, now);
        Assert.NotNull(monitor.MatchLive(id, "rclone/v1.75", now));
        Assert.Null(monitor.MatchLive(Guid.NewGuid(), "rclone/v1.75", now));
        Assert.Null(monitor.MatchLive(id, "rclone/v1.75", now + 6_000));
        monitor.RecordSessions([session with { State = "paused" }], server, now + 1_000);
        Assert.Null(monitor.MatchLive(id, "rclone/v1.75", now + 1_000));
        monitor.RecordSessions([session with { State = "buffering" }], server, now + 2_000);
        Assert.NotNull(monitor.MatchLive(id, "rclone/v1.75", now + 2_000));
        monitor.RecordSessions(
            [session, session with { SessionKey = "two", PlayerMachineIdentifier = "player-two" }],
            server,
            now + 3_000);
        var multiLive = monitor.MatchLive(id, "rclone/v1.75", now + 3_000);
        Assert.NotNull(multiLive);
        Assert.Equal("playback", multiLive.Purpose);
        Assert.Null(multiLive.Product);
    }

    [Fact]
    public void LiveAttributionAcceptsAnUnresolvedSessionOnlyWhenItsTitleNamesTheFile()
    {
        using var client = new PlexClient();
        var monitor = CreateMonitor(client);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var server = new PlexServerInfo("Plex", "1", "server");
        monitor.RecordSessions(
        [
            new PlexSessionObservation
            {
                SessionKey = "one",
                State = "playing",
                Title = "The L Word · Season 4 · Long Time Coming",
                MediaPartPath = "/library/not-a-link.mkv",
            },
        ], server, now);

        Assert.Equal("time-only", monitor.MatchLive(
            Guid.NewGuid(), "rclone/v1.75", now, "The.L.Word.S04E12.1080p.mkv")?.Confidence);
        Assert.Null(monitor.MatchLive(
            Guid.NewGuid(), "rclone/v1.75", now, "Clarksons.Farm.S01E03.mkv"));
    }

    [Fact]
    public void HostPrefixMappingFallsBackToPlexPathWhenTheMappedPathIsAbsent()
    {
        // Plex and NzbDAVex mounted the library at the same path, but the
        // prefix pair was written for the host. Production never produced an
        // exact match because the mapped directory did not exist in-container.
        var directory = Directory.CreateTempSubdirectory("nzbdavex-plex-prefix-");
        try
        {
            var id = Guid.NewGuid();
            var mediaPath = Path.Combine(directory.FullName, "episode.mkv");
            File.CreateSymbolicLink(mediaPath, $"/mount/.ids/{id}");
            var config = new ConfigManager();
            config.ApplyChanges(new Dictionary<string, string?>
            {
                ["plex.path-prefix"] = directory.FullName,
                ["plex.local-path-prefix"] = Path.Combine(directory.FullName, "missing-host-root"),
            });

            Assert.Equal(id, new PlexPathResolver(config).ResolveDavItemId(mediaPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static PlexReadAttributionMonitor CreateMonitor(PlexClient client)
    {
        var config = new ConfigManager();
        return new PlexReadAttributionMonitor(
            config,
            client,
            new PlexPathResolver(config));
    }

    private static ConfigManager EnabledConfig()
    {
        var config = new ConfigManager();
        config.ApplyChanges(new Dictionary<string, string?>
        {
            ["plex.enabled"] = "true",
            ["plex.base-url"] = "http://plex:32400",
            ["plex.token"] = "test-token",
        });
        return config;
    }

    private static HttpResponseMessage EmptyPlexResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""{"MediaContainer":{"machineIdentifier":"server"}}"""),
    };

    private sealed class PollHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => respond(request, cancellationToken);
    }
}
