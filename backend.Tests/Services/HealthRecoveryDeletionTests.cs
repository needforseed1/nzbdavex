using System.Net;
using System.Text.Json;
using NzbWebDAV.Clients.RadarrSonarr;
using NzbWebDAV.Services;
using static NzbWebDAV.Clients.RadarrSonarr.HealthRecoveryArrClient;

namespace NzbWebDAV.Tests.Services;

public class HealthRecoveryDeletionTests
{
    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);
    private static readonly JsonElement Profile = Json("""
        {"minFormatScore":50,"items":[{"quality":{"id":1},"allowed":true},{"quality":{"id":2},"allowed":true},{"quality":{"id":3},"allowed":false}]}
        """);
    private static Target File(int id, int episode, int episodeId) => new(9, id, $"/tv/Show/{episode}.mkv", "Original", [episodeId], [episode], 22,
        Json($$$$"""{"id":{{{{id}}}},"path":"/tv/Show/{{{{episode}}}}.mkv","customFormatScore":100,"quality":{"quality":{"id":2}}} """), Profile);

    [Theory]
    [InlineData(1, 50, true)]
    [InlineData(2, 50, true)]
    [InlineData(2, 49, false)]
    [InlineData(3, 100, false)]
    [InlineData(999, 100, false)]
    public void DeletedFileMayBeReplacedByLowerScoreButStillMustMeetProfile(int quality, int score, bool allowed)
    {
        var target = File(7, 12, 112) with { DeleteBeforeSearch = true };
        var release = Json($$$$"""
            {"title":"Replacement","guid":"g","indexerId":1,"protocol":"usenet","downloadAllowed":true,
             "approved":true,"rejected":false,"rejections":[],"movieRequested":true,"mappedMovieId":9,
             "customFormatScore":{{{{score}}}},"quality":{"quality":{"id":{{{{quality}}}}}}}
            """);
        Assert.Equal(allowed, HealthRecoverySelection.Select([release], "Radarr", target, []) is not null);
    }

    [Fact]
    public async Task EpisodeScopeUsesImportedFileEvenWhenOriginalNameIsSeasonPack()
    {
        var handler = new SonarrHandler();
        using var http = new HttpClient(handler);
        var client = new HealthRecoveryArrClient("http://sonarr", "test", "Sonarr", http);
        var target = await client.ScopeTargetAsync("Show.S22.Pack", [File(7, 12, 112)], default, episodeOnly: true);
        Assert.False(target.SeasonPack);
        Assert.Equal([112], target.EpisodeIds);
        Assert.Equal(7, Assert.Single(target.DeletionFiles!).FileId);
        await client.DeleteFilesAsync(target, default);
        Assert.Equal([7], handler.Deleted);
        Assert.True(await client.IsMissingAsync(target, default));
        Assert.True(handler.Files.ContainsKey(8));
        await client.DeleteFilesAsync(target, default);
        Assert.Equal([7], handler.Deleted);
    }

    [Fact]
    public async Task FullPackSnapshotsAndDeletesOtherImportedFilesInSeason()
    {
        var handler = new SonarrHandler();
        using var http = new HttpClient(handler);
        var client = new HealthRecoveryArrClient("http://sonarr", "test", "Sonarr", http);
        var target = await client.ScopeTargetAsync("Show.S22.Pack", [File(7, 12, 112)], default);
        Assert.True(target.SeasonPack);
        Assert.Single(target.SourceFiles!);
        Assert.Equal([7, 8], target.DeletionFiles!.Select(f => f.FileId));
        await client.DeleteFilesAsync(target, default);
        Assert.Equal([7, 8], handler.Deleted);
        Assert.True(await client.IsMissingAsync(target, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedFileStopsDeletionIncludingAfterPartialAttempt(bool changedPath)
    {
        var handler = new SonarrHandler();
        using var http = new HttpClient(handler);
        var client = new HealthRecoveryArrClient("http://sonarr", "test", "Sonarr", http);
        var target = await client.ScopeTargetAsync("Show.S22.Pack", [File(7, 12, 112)], default);
        handler.Files.Remove(7); // Earlier DELETE completed before recovery restarted.
        handler.EpisodeFiles[112] = 0;
        if (changedPath) handler.Files[8] = "/tv/Show/13-new.mkv";
        else
        {
            handler.Files.Remove(8);
            handler.Files[80] = "/tv/Show/13.mkv";
            handler.EpisodeFiles[113] = 80;
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.DeleteFilesAsync(target, default));
        Assert.Empty(handler.Deleted);
    }

    [Fact]
    public async Task MissingEpisodeMetadataCannotBeTreatedAsMissingFile()
    {
        var handler = new SonarrHandler();
        using var http = new HttpClient(handler);
        var client = new HealthRecoveryArrClient("http://sonarr", "test", "Sonarr", http);
        var target = File(7, 12, 112);
        handler.EpisodeFiles.Remove(112);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.IsMissingAsync(target, default));
        handler.SeriesExists = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.IsMissingAsync(target, default));
    }

    [Fact]
    public async Task MovieDeletionIsIdempotentAndRefusesNewImportedFile()
    {
        var handler = new MovieHandler();
        using var http = new HttpClient(handler);
        var client = new HealthRecoveryArrClient("http://radarr", "test", "Radarr", http);
        var file = File(7, 12, 112);
        var target = await client.ScopeTargetAsync("Movie", [file], default);
        await client.DeleteFilesAsync(target, default);
        await client.DeleteFilesAsync(target, default);
        Assert.Equal(1, handler.Deletes);
        Assert.True(await client.IsMissingAsync(target, default));
        handler.FileId = 70;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.DeleteFilesAsync(target, default));
        Assert.Equal(1, handler.Deletes);
    }

    [Fact]
    public async Task FailedDeleteCannotBeFollowedBySearchAsIfMissing()
    {
        var handler = new MovieHandler { DeleteStatus = HttpStatusCode.InternalServerError };
        using var http = new HttpClient(handler);
        var client = new HealthRecoveryArrClient("http://radarr", "test", "Radarr", http);
        var target = await client.ScopeTargetAsync("Movie", [File(7, 12, 112)], default);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.DeleteFilesAsync(target, default));
        Assert.False(await client.IsMissingAsync(target, default));
    }

    [Fact]
    public async Task ReplacementRequiresEveryEpisodeToStillHaveANewImportedFile()
    {
        var handler = new SonarrHandler();
        using var http = new HttpClient(handler);
        var client = new HealthRecoveryArrClient("http://sonarr", "test", "Sonarr", http);
        var target = await client.ScopeTargetAsync("Show.S22.Pack", [File(7, 12, 112)], default);
        Assert.False(await client.HasReplacementFilesAsync(target, default));
        await client.DeleteFilesAsync(target, default);
        Assert.False(await client.HasReplacementFilesAsync(target, default));
        handler.Files[70] = "/tv/Show/12.mkv";
        handler.EpisodeFiles[112] = 70;
        Assert.False(await client.HasReplacementFilesAsync(target, default));
        handler.Files[80] = "/tv/Show/13.mkv";
        handler.EpisodeFiles[113] = 80;
        Assert.True(await client.HasReplacementFilesAsync(target, default));
        handler.Files.Remove(70);
        handler.EpisodeFiles[112] = 0;
        Assert.False(await client.HasReplacementFilesAsync(target, default));
    }

    [Fact]
    public async Task MovieReplacementRequiresNewFileIdAndAllowsReusedPath()
    {
        var handler = new MovieHandler();
        using var http = new HttpClient(handler);
        var client = new HealthRecoveryArrClient("http://radarr", "test", "Radarr", http);
        var target = await client.ScopeTargetAsync("Movie", [File(7, 12, 112)], default);
        Assert.False(await client.HasReplacementFilesAsync(target, default));
        handler.FileId = 0;
        Assert.False(await client.HasReplacementFilesAsync(target, default));
        handler.FileId = 70;
        Assert.True(await client.HasReplacementFilesAsync(target, default));
    }

    [Fact]
    public async Task RefreshProfileUsesCurrentRequirementsWithoutChangingRecoverySnapshots()
    {
        var handler = new SonarrHandler();
        using var http = new HttpClient(handler);
        var client = new HealthRecoveryArrClient("http://sonarr", "test", "Sonarr", http);
        var original = await client.ScopeTargetAsync("Show.S22.Pack", [File(7, 12, 112)], default);
        var target = original with { DeleteBeforeSearch = true, SourceItemIds = [Guid.NewGuid()] };
        var refreshed = await client.RefreshProfileAsync(target, default);
        Assert.Equal(200, Number(refreshed.Profile, "minFormatScore"));
        Assert.Same(target.DeletionFiles, refreshed.DeletionFiles);
        Assert.Same(target.SourceItemIds, refreshed.SourceItemIds);
        Assert.Same(target.SourceFiles, refreshed.SourceFiles);
        Assert.Same(target.EpisodeIds, refreshed.EpisodeIds);
        Assert.True(refreshed.DeleteBeforeSearch);
        Assert.True(refreshed.SeasonPack);
        Assert.Equal(target.File, refreshed.File);
        var release = Json("""{"quality":{"quality":{"id":1}},"customFormatScore":100}""");
        Assert.True(HealthRecoverySelection.MeetsProfileRequirements(release, target.Profile));
        Assert.False(HealthRecoverySelection.MeetsProfileRequirements(release, refreshed.Profile));
        Assert.Empty(handler.Deleted);
    }

    [Fact]
    public async Task FullSeasonRefusesDeletionWhenSeasonHasUnairedEpisodes()
    {
        var handler = new SonarrHandler
        {
            ExtraEpisodes =
            [
                new { id = 114, episodeFileId = 0, seasonNumber = 22, episodeNumber = 14, monitored = true, airDateUtc = DateTimeOffset.UtcNow.AddDays(7).ToString("O") },
            ],
        };
        using var http = new HttpClient(handler);
        var client = new HealthRecoveryArrClient("http://sonarr", "test", "Sonarr", http);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ScopeTargetAsync("Show.S22.Pack", [File(7, 12, 112)], default));
        Assert.Contains("unaired", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Deleted);
    }

    [Fact]
    public async Task FullSeasonExcludesUnmonitoredMissingEpisodesAndAcceptsFullSeasonPack()
    {
        var handler = new SonarrHandler
        {
            ExtraEpisodes =
            [
                new { id = 114, episodeFileId = 0, seasonNumber = 22, episodeNumber = 14, monitored = false, airDateUtc = DateTimeOffset.UtcNow.AddDays(-30).ToString("O") },
            ],
        };
        using var http = new HttpClient(handler);
        var client = new HealthRecoveryArrClient("http://sonarr", "test", "Sonarr", http);
        var target = await client.ScopeTargetAsync("Show.S22.Pack", [File(7, 12, 112)], default);
        target = target with { DeleteBeforeSearch = true };
        Assert.True(target.SeasonPack);
        Assert.Equal([112, 113], target.EpisodeIds);

        await client.DeleteFilesAsync(target, default);
        Assert.Equal([7, 8], handler.Deleted);
        Assert.True(await client.IsMissingAsync(target, default));

        var packRelease = Json("""
            {"title":"Show.S22.1080p","guid":"pack-1","indexerId":1,"protocol":"usenet","downloadAllowed":true,
             "approved":true,"rejected":false,"rejections":[],"episodeRequested":true,"mappedSeriesId":9,
             "mappedSeasonNumber":22,"fullSeason":true,
             "mappedEpisodeInfo":[{"id":112},{"id":113},{"id":114}],
             "customFormatScore":100,"quality":{"quality":{"id":2}}}
            """);
        Assert.NotNull(HealthRecoverySelection.Select([packRelease], "Sonarr", target, []));

        handler.Files[70] = "/tv/Show/12.mkv";
        handler.EpisodeFiles[112] = 70;
        handler.Files[80] = "/tv/Show/13.mkv";
        handler.EpisodeFiles[113] = 80;
        Assert.True(await client.HasReplacementFilesAsync(target, default));
    }

    private sealed class MovieHandler : HttpMessageHandler
    {
        public int FileId = 7;
        public int Deletes;
        public HttpStatusCode DeleteStatus = HttpStatusCode.OK;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Delete)
            {
                Deletes++;
                if (DeleteStatus == HttpStatusCode.OK) FileId = 0;
                return Task.FromResult(new HttpResponseMessage(DeleteStatus));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    id = 9, hasFile = FileId > 0,
                    movieFile = new { id = FileId, path = "/tv/Show/12.mkv" },
                })),
            });
        }
    }

    private sealed class SonarrHandler : HttpMessageHandler
    {
        public Dictionary<int, string> Files { get; } = new() { [7] = "/tv/Show/12.mkv", [8] = "/tv/Show/13.mkv" };
        public Dictionary<int, int> EpisodeFiles { get; } = new() { [112] = 7, [113] = 8 };
        public List<object> ExtraEpisodes { get; set; } = [];
        public List<int> Deleted { get; } = [];
        public bool SeriesExists = true;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            object body;
            if (request.Method == HttpMethod.Delete)
            {
                var id = int.Parse(request.RequestUri.Segments[^1]);
                Deleted.Add(id);
                Files.Remove(id);
                foreach (var episode in EpisodeFiles.Where(p => p.Value == id).Select(p => p.Key).ToArray()) EpisodeFiles[episode] = 0;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
            body = path switch
            {
                "/api/v3/series/9" => new { id = SeriesExists ? 9 : 0, qualityProfileId = 2 },
                "/api/v3/qualityprofile/2" => Json("""{"id":2,"minFormatScore":200,"items":[{"quality":{"id":1},"allowed":true}]}"""),
                "/api/v3/episode?seriesId=9" => EpisodeFiles
                    .Select(p => (object)new { id = p.Key, episodeFileId = p.Value, seasonNumber = 22, episodeNumber = p.Key - 100 })
                    .Concat(ExtraEpisodes),
                "/api/v3/episodefile?seriesId=9" => Files.Select(p => new { id = p.Key, path = p.Value }),
                _ => throw new InvalidOperationException("Unexpected request: " + path),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) });
        }
    }
}
