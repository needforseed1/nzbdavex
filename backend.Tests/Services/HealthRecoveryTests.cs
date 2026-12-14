using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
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

public class HealthRecoveryTests
{
    private const string FileJson = """
        {"id":7,"path":"/library/Movie/file.mkv","sceneName":"Original.Release","customFormatScore":100,
         "quality":{"quality":{"id":10},"revision":{"version":1,"real":0,"isRepack":false}}}
        """;
    private const string ProfileJson = """
        {"id":1,"minFormatScore":50,"items":[
          {"quality":{"id":99},"allowed":true},
          {"id":1000,"allowed":true,"items":[{"quality":{"id":10},"allowed":true},{"quality":{"id":11},"allowed":true}]},
          {"quality":{"id":2},"allowed":true}]}
        """;
    private static Target MovieTarget => new(1, 7, "/library/Movie/file.mkv", "Original.Release", [], [], 0,
        JsonSerializer.Deserialize<JsonElement>(FileJson), JsonSerializer.Deserialize<JsonElement>(ProfileJson));
    private static JsonElement Release(string title = "New.Release", Action<JsonObject>? change = null)
    {
        var node = JsonNode.Parse("""
            {"guid":"new-guid","indexerId":3,"title":"New.Release","protocol":"usenet","downloadAllowed":true,
             "approved":false,"rejected":true,"temporarilyRejected":false,"rejections":["Existing file meets cutoff: Remux"],
             "movieRequested":true,"mappedMovieId":1,"customFormatScore":100,
             "quality":{"quality":{"id":10},"revision":{"version":1,"real":0,"isRepack":false}}}
            """)!.AsObject();
        node["title"] = title;
        change?.Invoke(node);
        return JsonSerializer.SerializeToElement(node);
    }

    [Fact]
    public void PreservesArrProfileRankingAndExcludesOriginalAcrossIndexers()
    {
        var original = Release("Original.Release.nzb");
        var best = Release("Best.Release", n => n["qualityWeight"] = 1);
        var worse = Release("Other.Release", n => n["qualityWeight"] = 9999);
        var selected = HealthRecoverySelection.Select([original, best, worse], "Radarr", MovieTarget, ["Original Release"]);
        Assert.Equal("Best.Release", Text(selected!.Value, "title"));
    }

    [Theory]
    [InlineData("Quality is not wanted in profile")]
    [InlineData("Release is blocklisted")]
    [InlineData("Not enough custom format score")]
    [InlineData("Unknown future rejection")]
    [InlineData("Existing file on disk is unsafe for some future reason")]
    public void OnlyBypassesKnownExistingFileDecisions(string rejection)
    {
        var candidate = Release(change: n => n["rejections"] = new JsonArray("Existing file meets cutoff: Remux", rejection));
        Assert.Null(HealthRecoverySelection.Select([candidate], "Radarr", MovieTarget, []));
    }

    [Theory]
    [InlineData("Existing file meets cutoff: Remux")]
    [InlineData("Existing file on disk is of equal or higher preference: Remux")]
    [InlineData("Existing file and the Quality profile does not allow upgrades")]
    [InlineData("Existing file on disk and Quality Profile 'Remux' does not allow upgrades")]
    public void AllowsSameQualityReplacementDespiteExistingFile(string rejection)
    {
        var candidate = Release(change: n => n["rejections"] = new JsonArray(rejection));
        Assert.NotNull(HealthRecoverySelection.Select([candidate], "Radarr", MovieTarget, []));
    }

    [Theory]
    [InlineData("protocol", "torrent")]
    [InlineData("mappedMovieId", "2")]
    [InlineData("downloadAllowed", "false")]
    [InlineData("temporarilyRejected", "true")]
    [InlineData("movieRequested", "false")]
    public void RejectsWrongIdentityProtocolAndUnavailableCandidates(string property, string value)
    {
        var candidate = Release(change: n => n[property] = property == "protocol" ? JsonValue.Create(value) : JsonNode.Parse(value));
        Assert.Null(HealthRecoverySelection.Select([candidate], "Radarr", MovieTarget, []));
    }

    [Theory]
    [InlineData(99, 100, false)] // Larger quality ID is lower in this profile.
    [InlineData(10, 99, false)]
    [InlineData(11, 100, true)] // Same profile group.
    [InlineData(2, 50, true)]  // Higher profile quality may have lower CF score.
    [InlineData(2, 49, false)] // But never below the profile minimum.
    public void FollowsProfileGroupsAndRejectsImportDowngrades(int quality, int score, bool allowed)
    {
        var candidate = Release(change: n => { n["quality"]!["quality"]!["id"] = quality; n["customFormatScore"] = score; });
        Assert.Equal(allowed, HealthRecoverySelection.CanImportWithoutDowngrade(candidate, MovieTarget.File, MovieTarget.Profile));
    }

    [Fact]
    public void SonarrRequiresExactMappedEpisodesAndRejectsSeasonPacks()
    {
        var target = MovieTarget with { EpisodeIds = [12, 13], EpisodeNumbers = [1, 2], SeasonNumber = 1 };
        JsonElement EpisodeRelease(int[] ids, bool pack = false) => Release(change: n =>
        {
            n["mappedSeriesId"] = 1; n["episodeRequested"] = true; n["fullSeason"] = pack;
            n["mappedEpisodeInfo"] = JsonSerializer.SerializeToNode(ids.Select(id => new { id }));
        });
        Assert.NotNull(HealthRecoverySelection.Select([EpisodeRelease([12, 13])], "Sonarr", target, []));
        Assert.Null(HealthRecoverySelection.Select([EpisodeRelease([12])], "Sonarr", target, []));
        Assert.Null(HealthRecoverySelection.Select([EpisodeRelease([12, 13, 14])], "Sonarr", target, []));
        Assert.Null(HealthRecoverySelection.Select([EpisodeRelease([12, 13], true)], "Sonarr", target, []));
    }

    [Theory]
    [InlineData("********")]
    [InlineData("different-valid-internal-key")]
    [InlineData(null)]
    public async Task DownloadClientIdentityDoesNotDependOnReturnedSecret(string? savedKey)
    {
        var client = JsonSerializer.SerializeToElement(new { id = 5, enable = true, implementation = "Sabnzbd",
            fields = new[] { new { name = "apiKey", value = savedKey } } });
        Assert.Equal(5, await HealthRecoverySelection.SelectDownloadClientAsync([client], (_, _) => Task.FromResult(true), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => HealthRecoverySelection.SelectDownloadClientAsync([client], (_, _) => Task.FromResult(false), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => HealthRecoverySelection.SelectDownloadClientAsync([client, client], (_, _) => Task.FromResult(true), default));
    }

    [Fact]
    public async Task MultipleSabClientsCanCoexistWhenOnlyOneReachesThisInstance()
    {
        JsonElement Client(int id, bool enabled = true, string implementation = "Sabnzbd") =>
            JsonSerializer.SerializeToElement(new { id, enable = enabled, implementation });
        var checkedIds = new List<int>();
        var selected = await HealthRecoverySelection.SelectDownloadClientAsync(
            [Client(1), Client(5), Client(6, false), Client(7, implementation: "Transmission")],
            (client, _) => { var id = Number(client, "id"); checkedIds.Add(id); return Task.FromResult(id == 5); }, default);
        Assert.Equal(5, selected);
        Assert.Equal([1, 5], checkedIds);
        await Assert.ThrowsAsync<InvalidOperationException>(() => HealthRecoverySelection.SelectDownloadClientAsync(
            [Client(1), Client(5)], (client, _) => Number(client, "id") == 1
                ? Task.FromException<bool>(new HttpRequestException("Unreachable")) : Task.FromResult(true), default));
    }

    [Fact]
    public async Task ManualRequestIsIdempotentAndStaleRetriesCannotResubmit()
    {
        await using var fixture = await Fixture.Create();
        var first = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        var id = first.RunId;
        Assert.Equal(id, (await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default)).RunId);
        first.State = "Failed";
        await fixture.Db.SaveChangesAsync();
        Assert.Equal(id, (await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default)).RunId);
        var retry = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, id, default);
        Assert.NotEqual(id, retry.RunId);
        Assert.Equal(retry.RunId, (await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, id, default)).RunId);
    }

    [Fact]
    public async Task SuccessfulRecheckBlocksRecoveryFromStaleFailure()
    {
        await using var fixture = await Fixture.Create();
        fixture.Db.HealthCheckResults.Add(new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = fixture.Result.DavItemId,
            CreatedAt = fixture.Result.CreatedAt.AddSeconds(1), Path = fixture.Result.Path, Result = HealthCheckResult.HealthResult.Healthy });
        await fixture.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<BadHttpRequestException>(() => fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default));
        Assert.Empty(fixture.Handler.Posts);
    }

    [Fact]
    public async Task IncompleteLibraryScanReportsItsCauseWithoutTouchingArr()
    {
        await using var fixture = await Fixture.Create();
        fixture.Handler.ScanError = "Library traversal failed with exit code 1: find: /library/locked: Permission denied\nfind: /library/other: Permission denied";
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SearchAndGrabAsync(fixture.Db, job, default));
        Assert.Contains("find: /library/locked: Permission denied", error.Message);
        Assert.DoesNotContain("/library/other", error.Message);
        Assert.Empty(fixture.Handler.Events);
    }

    [Fact]
    public async Task EmptyLibraryFolderIsNotTakenAsProofThatTheFileIsUnlinked()
    {
        await using var fixture = await Fixture.Create();
        fixture.Handler.EmptyFolder = "/library/movies";
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SearchAndGrabAsync(fixture.Db, job, default));
        Assert.StartsWith(HealthRecoveryService.LibraryScanDoubtMessage, error.Message);
        Assert.Contains("/library/movies", error.Message);
        Assert.Empty(fixture.Handler.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SearchGrabAndVerifiedImportDeleteLibraryFileBeforeSearchAndUseOnlyOnePost(bool sonarr)
    {
        await using var fixture = await Fixture.Create(sonarr);
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        Assert.Equal("Monitoring", job.State);
        Assert.Equal([7], fixture.Handler.DeletedIds);
        Assert.True(fixture.Handler.Events.FindIndex(e => e.StartsWith("DELETE ", StringComparison.Ordinal))
            < fixture.Handler.Events.FindIndex(e => e.StartsWith("GET /api/v3/release?", StringComparison.Ordinal)));
        Assert.Single(fixture.Handler.Posts);
        var post = JsonSerializer.Deserialize<JsonElement>(fixture.Handler.Posts.Single());
        Assert.Equal("new-guid", Text(post, "guid"));
        Assert.Equal(3, Number(post, "indexerId"));
        Assert.Equal(5, Number(post, "downloadClientId"));
        Assert.False(post.TryGetProperty("shouldOverride", out _));
        Assert.Equal(3, post.EnumerateObject().Count());
        var source = await HealthRecoveryService.MatchSubmissionAsync(fixture.Db, "New.Release.nzb", "sab", default);
        Assert.True(HealthRecoveryService.TryGetRunId(source, out var runId));
        Assert.Equal(job.RunId, runId);
        fixture.Handler.Grabbed = true;
        await fixture.Service.MonitorAsync(fixture.Db, job, default);
        Assert.Equal(fixture.Handler.DownloadId, job.DownloadId);
        fixture.Handler.Imported = true;
        await fixture.Service.MonitorAsync(fixture.Db, job, default);
        Assert.Equal("Attention", job.State); // Import alone cannot claim verified recovery.
        job.VerifiedDownloadId = fixture.Handler.DownloadId;
        await fixture.Db.SaveChangesAsync();
        await fixture.Service.MonitorAsync(fixture.Db, job, default);
        Assert.Equal("Replaced", job.State);
        Assert.Single(fixture.Handler.Posts);
        Assert.True(await fixture.Db.Items.AnyAsync(x => x.Id == fixture.Result.DavItemId));
        Assert.Equal(HealthCheckResult.HealthResult.Unhealthy, (await fixture.Db.HealthCheckResults.SingleAsync()).Result);
    }

    [Theory]
    [InlineData("House.S01")]
    [InlineData("House.S01.1080p.BluRay.REMUX.AVC.DTS-HD.MA.5.1-EPSiLON")]
    public async Task SeasonPackRecoveryIsSharedAndRequiresFullCoverageBeforeRetiringOriginal(string originalName)
    {
        await using var fixture = await Fixture.Create(sonarr: true, seasonPack: true, recoveryScope: "season-pack");
        (await fixture.Db.NzbNames.SingleAsync()).FileName = originalName + ".nzb";
        var other = await fixture.Db.Items.SingleAsync(x => x.Id != fixture.Result.DavItemId);
        var otherResult = new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = other.Id, Path = other.Path,
            CreatedAt = DateTimeOffset.UtcNow, Result = HealthCheckResult.HealthResult.Unhealthy };
        fixture.Db.HealthCheckResults.Add(otherResult);
        var check = new HealthCheckJob { DavItemId = other.Id, RunId = Guid.NewGuid(), State = "Pending", Revision = 1 };
        fixture.Db.HealthCheckJobs.Add(check);
        await fixture.Db.SaveChangesAsync();
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        Assert.Equal(job.RunId, (await fixture.Service.EnqueueAsync(fixture.Db, otherResult.Id, null, default)).RunId);
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        Assert.Equal("SeasonPack", job.Scope);
        var target = JsonSerializer.Deserialize<Target>(job.TargetJson!)!;
        Assert.True(target.SeasonPack);
        Assert.Equal([12, 13], target.EpisodeIds);
        Assert.Equal(2, target.SourceFiles!.Length);
        Assert.Equal([7, 9], fixture.Handler.DeletedIds.Order());
        Assert.Single(fixture.Handler.Posts);
        Assert.Equal("New.Release", job.ReleaseTitle); // Never the higher-listed episode-only result.
        fixture.Handler.Grabbed = true;
        fixture.Handler.PartialImport = true;
        job.VerifiedDownloadId = fixture.Handler.DownloadId;
        await fixture.Db.SaveChangesAsync();
        await fixture.Service.MonitorAsync(fixture.Db, job, default);
        Assert.NotEqual("Replaced", job.State);
        Assert.Contains("1 of 2", job.Message);
        Assert.Equal(2, await HealthCheckService.GetHealthCheckQueueItemsQuery(new DavDatabaseClient(fixture.Db)).CountAsync());
        fixture.Handler.Imported = true;
        fixture.Handler.KeepOldLink = true;
        await fixture.Service.MonitorAsync(fixture.Db, job, default);
        Assert.Equal("Attention", job.State); // Arr history cannot override remaining original library links.
        fixture.Handler.KeepOldLink = false;
        await fixture.Service.MonitorAsync(fixture.Db, job, default);
        Assert.Equal("Replaced", job.State);
        Assert.Empty(await HealthCheckService.GetHealthCheckQueueItemsQuery(new DavDatabaseClient(fixture.Db)).ToListAsync());
        Assert.Equal(2, await fixture.Db.Items.CountAsync()); // Archived data remains; no deletion.
        Assert.All(await fixture.Db.HealthCheckResults.AsNoTracking().ToListAsync(), r =>
        {
            Assert.Equal(HealthCheckResult.HealthResult.Unhealthy, r.Result);
            Assert.Equal(HealthCheckResult.RepairAction.Replaced, r.RepairStatus);
        });
        await fixture.Db.Entry(check).ReloadAsync();
        Assert.Equal("Cancelled", check.State);
        Assert.Equal(2, check.Revision);
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(200, true)]
    public async Task FullSeasonDeletesEarlierEpisodeRepairAndUsesCurrentProfile(int existingScore, bool expectedGrab)
    {
        await using var fixture = await Fixture.Create(sonarr: true, seasonPack: true, recoveryScope: "season-pack");
        var other = await fixture.Db.Items.SingleAsync(x => x.Id != fixture.Result.DavItemId);
        other.NzbBlobId = Guid.NewGuid(); // An episode previously repaired from a different NZB.
        await fixture.Db.SaveChangesAsync();
        fixture.Handler.OtherEpisodeScore = existingScore;
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        Assert.Equal("SeasonPack", job.Scope);
        if (!expectedGrab)
        {
            Assert.Equal("NoMatch", job.State);
            Assert.Empty(fixture.Handler.Posts);
            return;
        }
        Assert.Single(fixture.Handler.Posts);
        var target = JsonSerializer.Deserialize<Target>(job.TargetJson!)!;
        Assert.Equal([12, 13], target.EpisodeIds);
        Assert.Single(target.SourceFiles!);
        Assert.Equal(2, target.ComparisonFiles!.Length);
        fixture.Handler.Grabbed = fixture.Handler.Imported = true;
        job.VerifiedDownloadId = fixture.Handler.DownloadId;
        await fixture.Db.SaveChangesAsync();
        await fixture.Service.MonitorAsync(fixture.Db, job, default);
        Assert.Equal("Replaced", job.State);
        Assert.Equal(other.Id, (await HealthCheckService.GetHealthCheckQueueItemsQuery(new DavDatabaseClient(fixture.Db)).SingleAsync()).Id);
    }

    [Theory]
    [InlineData("unrecognized-release")]
    [InlineData("House.S02")]
    public async Task UnknownOrConflictingOriginalScopeCannotTriggerAGrab(string originalName)
    {
        await using var fixture = await Fixture.Create(sonarr: true, seasonPack: true, recoveryScope: "season-pack");
        var name = await fixture.Db.NzbNames.SingleAsync();
        name.FileName = originalName + ".nzb";
        await fixture.Db.SaveChangesAsync();
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SearchAndGrabAsync(fixture.Db, job, default));
        Assert.Empty(fixture.Handler.Posts);
    }

    [Fact]
    public async Task SeasonPackDoesNotFallBackToAnEpisodeWhenNoPackIsAvailable()
    {
        await using var fixture = await Fixture.Create(sonarr: true, seasonPack: true, recoveryScope: "season-pack");
        fixture.Handler.OnlyEpisode = true;
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        Assert.Equal("NoMatch", job.State);
        Assert.Contains("season pack", job.Message);
        Assert.Empty(fixture.Handler.Posts);
    }

    [Fact]
    public async Task ScopeMigrationDoesNotTreatLegacyFileImportAsNzbReplacement()
    {
        await using var fixture = await Fixture.Create(sonarr: true, seasonPack: true, recoveryScope: "season-pack");
        var legacy = new HealthRecovery { DavItemId = fixture.Result.DavItemId, ResultId = fixture.Result.Id,
            RunId = Guid.NewGuid(), State = "Imported", Scope = "Legacy", Revision = 1 };
        fixture.Db.HealthRecoveries.Add(legacy);
        await fixture.Db.SaveChangesAsync();
        await fixture.Db.Database.ExecuteSqlRawAsync("DROP INDEX IX_HealthRecoveries_SourceNzbId; ALTER TABLE HealthRecoveries DROP COLUMN SourceNzbId; ALTER TABLE HealthRecoveries DROP COLUMN Scope;");
        foreach (var operation in new NzbWebDAV.Database.Migrations.AddNzbRecoveryScope().UpOperations.Cast<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
            await fixture.Db.Database.ExecuteSqlRawAsync(operation.Sql);
        await fixture.Db.Entry(legacy).ReloadAsync();
        Assert.Equal("Partial", legacy.State);
        Assert.Null(legacy.SourceNzbId);
        Assert.True(HealthRecovery.CanRetry(legacy.State));
        Assert.Equal(2, await HealthCheckService.GetHealthCheckQueueItemsQuery(new DavDatabaseClient(fixture.Db)).CountAsync());
        var restarted = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, legacy.RunId, default);
        Assert.NotNull(restarted.SourceNzbId);
        Assert.Equal("Queued", restarted.State);
    }

    [Fact]
    public async Task UncertainPostIsNeverReplayedAndCanReconcileAfterRestart()
    {
        await using var fixture = await Fixture.Create();
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        fixture.Handler.Uncertain = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Service.SearchAndGrabAsync(fixture.Db, job, default));
        Assert.Equal("Submitting", job.State);
        Assert.False(HealthRecovery.CanRetry(job.State));
        fixture.Db.ChangeTracker.Clear();
        job = await fixture.Db.HealthRecoveries.SingleAsync();
        fixture.Handler.Grabbed = true;
        await fixture.Service.MonitorAsync(fixture.Db, job, default);
        Assert.Equal("Monitoring", job.State);
        Assert.Single(fixture.Handler.Posts);
        Assert.True(await fixture.Db.Items.AnyAsync(x => x.Id == fixture.Result.DavItemId));
    }

    [Fact]
    public async Task NoCandidateLeavesLibraryFileDeletedAndDoesNotSendDownload()
    {
        await using var fixture = await Fixture.Create();
        fixture.Handler.NoCandidates = true;
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        Assert.Equal("NoMatch", job.State);
        Assert.Empty(fixture.Handler.Posts);
        Assert.Equal([7], fixture.Handler.DeletedIds);
        Assert.True(await fixture.Db.Items.AnyAsync(x => x.Id == fixture.Result.DavItemId));
    }

    [Fact]
    public async Task MigrationCreatesThePersistedRecoveryContract()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Db.Database.ExecuteSqlRawAsync("DROP TABLE HealthRecoveries");
        var migration = new NzbWebDAV.Database.Migrations.AddHealthRecoveries();
        foreach (var operation in migration.UpOperations.Cast<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
            await fixture.Db.Database.ExecuteSqlRawAsync(operation.Sql);
        foreach (var operation in new NzbWebDAV.Database.Migrations.AddNzbRecoveryScope().UpOperations.Cast<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
            await fixture.Db.Database.ExecuteSqlRawAsync(operation.Sql);
        foreach (var operation in new NzbWebDAV.Database.Migrations.AddAutomaticHealthRecovery().UpOperations.Cast<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
            await fixture.Db.Database.ExecuteSqlRawAsync(operation.Sql);
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        job.VerifiedDownloadId = Guid.NewGuid().ToString();
        job.TargetJson = JsonSerializer.Serialize(MovieTarget);
        await fixture.Db.SaveChangesAsync();
        fixture.Db.ChangeTracker.Clear();
        var reloaded = await fixture.Db.HealthRecoveries.SingleAsync();
        Assert.Equal(job.RunId, reloaded.RunId);
        Assert.Equal(job.VerifiedDownloadId, reloaded.VerifiedDownloadId);
        Assert.Equal(MovieTarget.LinkPath, JsonSerializer.Deserialize<Target>(reloaded.TargetJson!)!.LinkPath);
    }

    [Fact]
    public async Task EpisodeRecoveryMigrationPreservesExistingJobsAndAllowsSiblingRecords()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Db.Database.ExecuteSqlRawAsync("DROP INDEX IX_HealthRecoveries_SourceNzbId; CREATE UNIQUE INDEX IX_HealthRecoveries_SourceNzbId ON HealthRecoveries(SourceNzbId) WHERE SourceNzbId IS NOT NULL;");
        var existing = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        existing.TargetJson = JsonSerializer.Serialize(MovieTarget);
        existing.State = "Monitoring";
        await fixture.Db.SaveChangesAsync();
        foreach (var operation in new NzbWebDAV.Database.Migrations.AllowEpisodeRecoveries().UpOperations
            .Cast<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
            await fixture.Db.Database.ExecuteSqlRawAsync(operation.Sql);
        fixture.Db.HealthRecoveries.Add(new HealthRecovery { DavItemId = Guid.NewGuid(),
            SourceNzbId = existing.SourceNzbId, Scope = "Episode", State = "Replaced" });
        await fixture.Db.SaveChangesAsync();
        fixture.Db.ChangeTracker.Clear();
        var saved = await fixture.Db.HealthRecoveries.SingleAsync(x => x.DavItemId == existing.DavItemId);
        Assert.Equal("Monitoring", saved.State);
        Assert.Equal(existing.TargetJson, saved.TargetJson);
        Assert.Equal(existing.RunId, saved.RunId);
        Assert.Equal(2, await fixture.Db.HealthRecoveries.CountAsync());
    }

    [Fact]
    public async Task EpisodeFromPackCanUseStandaloneReleaseWithSameSceneName()
    {
        await using var fixture = await Fixture.Create(sonarr: true, seasonPack: true);
        fixture.Handler.CandidateTitle = "Original.Release";
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        Assert.Equal("Monitoring", job.State);
        Assert.Equal("Original.Release", job.ReleaseTitle);
        Assert.Equal([7], fixture.Handler.DeletedIds);
        Assert.Single(fixture.Handler.Posts);
    }

    [Fact]
    public async Task RetryUsesUpdatedArrProfileWithoutDeletingAgain()
    {
        await using var fixture = await Fixture.Create();
        fixture.Handler.ProfileMinimum = 150;
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        Assert.Equal("NoMatch", job.State);
        fixture.Handler.ProfileMinimum = 50;
        job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, job.RunId, default);
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        Assert.Equal("Monitoring", job.State);
        Assert.Equal(50, Number(JsonSerializer.Deserialize<Target>(job.TargetJson!)!.Profile, "minFormatScore"));
        Assert.Equal([7], fixture.Handler.DeletedIds);
        Assert.Single(fixture.Handler.Posts);
    }

    [Fact]
    public async Task WrongHostWithSameApiKeyCannotReceiveRecoveryDownload()
    {
        await using var fixture = await Fixture.Create();
        fixture.Handler.WrongTarget = true;
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SearchAndGrabAsync(fixture.Db, job, default));
        Assert.Empty(fixture.Handler.Posts);
        Assert.Empty(fixture.Handler.DeletedIds);
    }

    [Fact]
    public async Task DisabledDownloadVerificationCannotDeleteTheOriginal()
    {
        await using var fixture = await Fixture.Create();
        fixture.Handler.Category = "unverified";
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SearchAndGrabAsync(fixture.Db, job, default));
        Assert.Empty(fixture.Handler.DeletedIds);
        Assert.Empty(fixture.Handler.Posts);
    }

    [Fact]
    public async Task RetryAfterNoMatchUsesPersistedScopeWhenOriginalMountAndLinksAreGone()
    {
        await using var fixture = await Fixture.Create();
        fixture.Handler.NoCandidates = true;
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        fixture.Handler.BeforeDelete = async () =>
        {
            var saved = await fixture.Db.HealthRecoveries.AsNoTracking().SingleAsync();
            var target = JsonSerializer.Deserialize<Target>(saved.TargetJson!)!;
            Assert.True(target.DeleteBeforeSearch);
            Assert.Contains(fixture.Result.DavItemId, target.SourceItemIds!);
            Assert.Equal(7, Assert.Single(target.DeletionFiles!).FileId);
        };
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        Assert.Equal("NoMatch", job.State);
        var savedTarget = job.TargetJson;
        var previousRunId = job.RunId;
        await fixture.Db.Items.ExecuteDeleteAsync();
        await fixture.Db.NzbNames.ExecuteDeleteAsync();
        fixture.Db.ChangeTracker.Clear();
        fixture.Handler.BeforeDelete = null;
        fixture.Handler.NoCandidates = false;
        job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, previousRunId, default);
        Assert.Equal(savedTarget, job.TargetJson);
        Assert.NotEqual(previousRunId, job.RunId);
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        Assert.Equal("Monitoring", job.State);
        Assert.Equal([7], fixture.Handler.DeletedIds);
        Assert.Single(fixture.Handler.Posts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartAfterPartialDeletionUsesSavedIdsAndPreservesNewReplacements(bool replacementAppeared)
    {
        await using var fixture = await Fixture.Create(sonarr: true, seasonPack: true, recoveryScope: "season-pack");
        fixture.Handler.FailDeleteId = 9;
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Service.SearchAndGrabAsync(fixture.Db, job, default));
        Assert.Equal([7], fixture.Handler.DeletedIds);
        Assert.NotNull(job.TargetJson);
        Assert.DoesNotContain(fixture.Handler.Events, e => e.StartsWith("GET /api/v3/release?", StringComparison.Ordinal));
        fixture.Db.ChangeTracker.Clear();
        job = await fixture.Db.HealthRecoveries.SingleAsync();
        fixture.Handler.FailDeleteId = null;
        fixture.Handler.PartialImport = replacementAppeared;
        if (replacementAppeared)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SearchAndGrabAsync(fixture.Db, job, default));
            Assert.Equal([7], fixture.Handler.DeletedIds);
            Assert.Empty(fixture.Handler.Posts);
        }
        else
        {
            await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
            Assert.Equal("Monitoring", job.State);
            Assert.Equal([7, 9], fixture.Handler.DeletedIds);
            Assert.Single(fixture.Handler.Posts);
        }
    }

    [Fact]
    public async Task DefaultEpisodeRepairFromPackLeavesSiblingQueuedAndAllowsItsRecovery()
    {
        await using var fixture = await Fixture.Create(sonarr: true, seasonPack: true);
        var sibling = await fixture.Db.Items.SingleAsync(x => x.Id != fixture.Result.DavItemId);
        var siblingResult = new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = sibling.Id,
            CreatedAt = fixture.Result.CreatedAt, Path = sibling.Path, Result = HealthCheckResult.HealthResult.Unhealthy };
        fixture.Db.HealthCheckResults.Add(siblingResult);
        var siblingCheck = new HealthCheckJob { DavItemId = sibling.Id, RunId = Guid.NewGuid(), State = "Pending" };
        fixture.Db.HealthCheckJobs.Add(siblingCheck);
        await fixture.Db.SaveChangesAsync();
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        var target = JsonSerializer.Deserialize<Target>(job.TargetJson!)!;
        Assert.Equal("Episode", job.Scope);
        Assert.False(target.SeasonPack);
        Assert.Equal([12], target.EpisodeIds);
        Assert.Equal([fixture.Result.DavItemId], target.SourceItemIds!);
        Assert.Equal([7], fixture.Handler.DeletedIds);
        fixture.Handler.Grabbed = fixture.Handler.Imported = true;
        job.VerifiedDownloadId = fixture.Handler.DownloadId;
        await fixture.Db.SaveChangesAsync();
        await fixture.Service.MonitorAsync(fixture.Db, job, default);
        Assert.Equal("Replaced", job.State);
        await fixture.Db.Entry(siblingCheck).ReloadAsync();
        Assert.Equal("Pending", siblingCheck.State);
        await fixture.Db.Entry(siblingResult).ReloadAsync();
        Assert.NotEqual(HealthCheckResult.RepairAction.Replaced, siblingResult.RepairStatus);
        Assert.Equal(sibling.Id, (await HealthCheckService.GetHealthCheckQueueItemsQuery(new DavDatabaseClient(fixture.Db)).SingleAsync()).Id);
        Assert.Equal(fixture.Result.Id, (await NzbWebDAV.Api.Controllers.HealthCheckQueries.RepairedResults(
            fixture.Db.HealthCheckResults, fixture.Db.HealthRecoveries).SingleAsync()).Id);
        var next = await fixture.Service.EnqueueAsync(fixture.Db, siblingResult.Id, null, default);
        Assert.NotEqual(job.RunId, next.RunId);
        Assert.Equal(sibling.Id, next.DavItemId);
        Assert.Equal("Queued", next.State);
        Assert.Equal(2, await fixture.Db.HealthRecoveries.CountAsync());
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void RequiresArrAutomaticFailureHandling(bool automatic, bool interactive, bool allowed)
    {
        var settings = JsonSerializer.SerializeToElement(new { enableCompletedDownloadHandling = true,
            autoRedownloadFailed = automatic, autoRedownloadFailedFromInteractiveSearch = interactive });
        if (allowed) HealthRecoverySelection.ValidateDownloadSettings(settings);
        else Assert.Throws<InvalidOperationException>(() => HealthRecoverySelection.ValidateDownloadSettings(settings));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"enableCompletedDownloadHandling\":true,\"autoRedownloadFailed\":true}")]
    [InlineData("{\"enableCompletedDownloadHandling\":true,\"autoRedownloadFailedFromInteractiveSearch\":true}")]
    [InlineData("{\"enableCompletedDownloadHandling\":false,\"autoRedownloadFailed\":true,\"autoRedownloadFailedFromInteractiveSearch\":true}")]
    public void MissingOrDisabledDownloadHandlingStopsRecovery(string json)
    {
        Assert.Throws<InvalidOperationException>(() =>
            HealthRecoverySelection.ValidateDownloadSettings(JsonSerializer.Deserialize<JsonElement>(json)));
    }

    [Fact]
    public async Task OtherDownloadsCannotOverwriteCorrelatedVerification()
    {
        await using var fixture = await Fixture.Create();
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        var expected = Guid.NewGuid();
        job.DownloadId = expected.ToString();
        await fixture.Db.SaveChangesAsync();
        Assert.Equal(0, await HealthRecoveryService.RecordVerificationAsync(fixture.Db, job.RunId, Guid.NewGuid(), default));
        Assert.Equal(1, await HealthRecoveryService.RecordVerificationAsync(fixture.Db, job.RunId, expected, default));
        Assert.Equal(0, await HealthRecoveryService.RecordVerificationAsync(fixture.Db, job.RunId, Guid.NewGuid(), default));
        Assert.True(await HealthRecoveryService.IsRecoveryDownloadAsync(fixture.Db, expected, default));
        Assert.False(await HealthRecoveryService.IsRecoveryDownloadAsync(fixture.Db, Guid.NewGuid(), default));
    }

    [Fact]
    public async Task DisabledAutomaticRepairStopsBeforeDeletionButManualRepairContinues()
    {
        await using var fixture = await Fixture.Create();
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        job.Automatic = true;
        await fixture.Db.SaveChangesAsync();
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        Assert.Equal("Queued", job.State);
        Assert.Null(job.TargetJson);
        Assert.Empty(fixture.Handler.DeletedIds);
        Assert.Empty(fixture.Handler.Posts);
        job.Automatic = false;
        await fixture.Db.SaveChangesAsync();
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        Assert.Single(fixture.Handler.DeletedIds);
        Assert.Single(fixture.Handler.Posts);
    }

    [Fact]
    public async Task DisablingAutomaticRepairAfterDeletionDoesNotAbandonSavedRecovery()
    {
        await using var fixture = await Fixture.Create();
        fixture.Config.UpdateValues([new() { ConfigName = "repair.auto-recovery-enabled", ConfigValue = "true" }]);
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        job.Automatic = true;
        fixture.Handler.BeforeDelete = () =>
        {
            fixture.Config.UpdateValues([new() { ConfigName = "repair.auto-recovery-enabled", ConfigValue = "false" }]);
            return Task.CompletedTask;
        };
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        Assert.Single(fixture.Handler.DeletedIds);
        Assert.Single(fixture.Handler.Posts);
        Assert.Equal("Monitoring", job.State);
    }

    [Fact]
    public async Task SeasonPackIgnoresImportedSubtitleExtraFilesDuringResolutionAndConfirmation()
    {
        await using var fixture = await Fixture.Create(sonarr: true, seasonPack: true, recoveryScope: "season-pack");
        var sourceId = (await fixture.Db.Items.FirstAsync()).NzbBlobId!.Value;
        var subtitle = new DavItem
        {
            Id = Guid.NewGuid(), ParentId = Guid.NewGuid(), Name = "file.en.srt", IdPrefix = "s",
            Type = DavItem.ItemType.UsenetFile, Path = "/content/tv/House.S01/file.en.srt", NzbBlobId = sourceId,
        };
        fixture.Db.Items.Add(subtitle);
        await fixture.Db.SaveChangesAsync();
        fixture.Handler.ExtraLinks.Add(("/library/Movie/file.en.srt", subtitle.Id));

        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        Assert.Equal("Monitoring", job.State);

        fixture.Handler.Grabbed = fixture.Handler.Imported = true;
        job.VerifiedDownloadId = fixture.Handler.DownloadId;
        await fixture.Db.SaveChangesAsync();
        await fixture.Service.MonitorAsync(fixture.Db, job, default);
        Assert.Equal("Replaced", job.State);
        // Subtitle is still retired from future health checks along with the replaced season pack.
        Assert.Empty(await HealthCheckService.GetHealthCheckQueueItemsQuery(new DavDatabaseClient(fixture.Db)).ToListAsync());
    }

    [Fact]
    public async Task NoOpMonitorPollDoesNotIncrementRevisionAndAttentionPollingBacksOff()
    {
        await using var fixture = await Fixture.Create();
        var job = await fixture.Service.EnqueueAsync(fixture.Db, fixture.Result.Id, null, default);
        await fixture.Service.SearchAndGrabAsync(fixture.Db, job, default);
        fixture.Handler.Grabbed = true;
        await fixture.Service.MonitorAsync(fixture.Db, job, default);
        var revAfterGrab = job.Revision;
        await fixture.Service.MonitorAsync(fixture.Db, job, default);
        Assert.Equal(revAfterGrab, job.Revision);

        // Unverified import puts the job into Attention; polling backs off and resets on revision change.
        fixture.Handler.Imported = true;
        await fixture.Service.MonitorAsync(fixture.Db, job, default);
        Assert.Equal("Attention", job.State);
        var revInAttention = job.Revision;
        await fixture.Service.MonitorAsync(fixture.Db, job, default);
        Assert.Equal(revInAttention, job.Revision);

        var t0 = DateTimeOffset.UtcNow;
        fixture.Service.RecordMonitorOutcome(job, t0);
        Assert.True(fixture.Service.ShouldSkipAttentionPoll(job.DavItemId, job.RunId, job.Revision, t0.AddSeconds(30)));
        Assert.False(fixture.Service.ShouldSkipAttentionPoll(job.DavItemId, job.RunId, job.Revision, t0.AddMinutes(1)));
        fixture.Service.RecordMonitorOutcome(job, t0.AddMinutes(1));
        Assert.True(fixture.Service.ShouldSkipAttentionPoll(job.DavItemId, job.RunId, job.Revision, t0.AddMinutes(2)));
        Assert.False(fixture.Service.ShouldSkipAttentionPoll(job.DavItemId, job.RunId, job.Revision, t0.AddMinutes(3)));
        // Revision change (e.g. manual intervention) clears backoff immediately.
        Assert.False(fixture.Service.ShouldSkipAttentionPoll(job.DavItemId, job.RunId, job.Revision + 1, t0.AddMinutes(1).AddSeconds(5)));
    }

    private sealed class Fixture(SqliteConnection connection, DavDatabaseContext db, HealthCheckResult result,
        HealthRecoveryService service, FakeArr handler, HttpClient http, ConfigManager config) : IAsyncDisposable
    {
        public DavDatabaseContext Db => db;
        public HealthCheckResult Result => result;
        public HealthRecoveryService Service => service;
        public FakeArr Handler => handler;
        public ConfigManager Config => config;
        public static async Task<Fixture> Create(bool sonarr = false, bool seasonPack = false, string recoveryScope = "episode")
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var config = new ConfigManager();
            config.UpdateValues([
                new() { ConfigName = "api.key", ConfigValue = "test-api-key" },
                new() { ConfigName = "repair.recovery-scope", ConfigValue = recoveryScope },
                new() { ConfigName = "api.ensure-article-existence-categories", ConfigValue = "movies" },
                new() { ConfigName = "media.library-dir", ConfigValue = "/library" },
                new() { ConfigName = "arr.instances", ConfigValue = "{\"RadarrInstances\":[{\"Host\":\"http://arr.test\",\"ApiKey\":\"test-arr-key\"}]}" },
            ]);
            var fileId = Guid.NewGuid();
            var blobId = Guid.NewGuid();
            var result = new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = fileId, Path = "/content/movies/Original.Release/file.mkv",
                CreatedAt = DateTimeOffset.UtcNow, Result = HealthCheckResult.HealthResult.Unhealthy };
            db.Items.Add(new DavItem { Id = fileId, ParentId = Guid.NewGuid(), Name = "file.mkv", IdPrefix = "a",
                Type = DavItem.ItemType.UsenetFile, Path = result.Path, NzbBlobId = blobId });
            db.NzbNames.Add(new NzbName { Id = blobId, FileName = sonarr ? seasonPack ? "House.S01.nzb" : "House.S01E01.nzb" : "Original.Release.nzb" });
            var secondId = Guid.NewGuid();
            if (seasonPack)
                db.Items.Add(new DavItem { Id = secondId, ParentId = Guid.NewGuid(), Name = "second.mkv", IdPrefix = "b",
                    Type = DavItem.ItemType.UsenetFile, Path = "/content/tv/House.S01/second.mkv", NzbBlobId = blobId });
            db.HealthCheckResults.Add(result);
            await db.SaveChangesAsync();
            var handler = new FakeArr { Sonarr = sonarr, Pack = seasonPack };
            var http = new HttpClient(handler);
            var arr = new HealthRecoveryArrClient("http://arr.test", "test-arr-key", sonarr ? "Sonarr" : "Radarr", http);
            var service = new HealthRecoveryService(config, () => [arr], _ =>
            {
                var links = new List<LibraryLinkScanner.DavItemLink>();
                void Add(string path, Guid id) => links.Add(new(path, id, new SymlinkAndStrmUtil.SymlinkInfo
                    { SymlinkPath = path, TargetPath = "/mount/.ids/" + id }));
                if (handler.HasOriginal(7) || handler.KeepOldLink) Add(MovieTarget.LinkPath, fileId);
                if (seasonPack && handler.HasOriginal(9)) Add("/library/Movie/second.mkv", secondId);
                foreach (var (path, id) in handler.ExtraLinks) Add(path, id);
                if (handler.ScanError is { } error) return Task.FromResult(new LibraryLinkScanner.ScanResult([], [], error));
                if (handler.EmptyFolder is { } folder) // The folder holding the file's link was not mounted.
                    return Task.FromResult(new LibraryLinkScanner.ScanResult([], [], null,
                        Folders: [new("/library/tv", 12), new(folder, 0)]));
                return Task.FromResult(new LibraryLinkScanner.ScanResult(links, links.Select(x => x.DavItemId).ToArray(), null));
            });
            return new(connection, db, result, service, handler, http, config);
        }
        public async ValueTask DisposeAsync() { service.Dispose(); http.Dispose(); await db.DisposeAsync(); await connection.DisposeAsync(); }
    }

    private sealed class FakeArr : HttpMessageHandler
    {
        public List<string> Posts { get; } = [];
        public List<string> Events { get; } = [];
        public List<int> DeletedIds { get; } = [];
        public List<(string Path, Guid Id)> ExtraLinks { get; } = [];
        public string DownloadId { get; } = Guid.NewGuid().ToString();
        public bool Grabbed, Imported, Uncertain, NoCandidates, WrongTarget, Sonarr, Pack, PartialImport, OnlyEpisode, KeepOldLink;
        public int OtherEpisodeScore = 100;
        public int ProfileMinimum = 50;
        public string CandidateTitle = "New.Release";
        public int? FailDeleteId;
        public string? EmptyFolder;
        public string Category = "movies";
        public Func<Task>? BeforeDelete;
        public string? ScanError;
        private int[] _searchedEpisodes = [12];
        private bool _searchedPack;
        public bool HasOriginal(int id) => !DeletedIds.Contains(id)
            && !(id == 7 && (Imported || PartialImport)) && !(id == 9 && Imported && _searchedEpisodes.Contains(13));
        private int CurrentFileId(int episodeId)
        {
            var original = episodeId == 12 ? 7 : 9;
            if (_searchedEpisodes.Contains(episodeId) && (Imported || (PartialImport && episodeId == _searchedEpisodes[0])))
                return episodeId == 12 ? 8 : 10;
            return HasOriginal(original) ? original : 0;
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Events.Add(request.Method + " " + path + request.RequestUri.Query);
            if (path == "/api")
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.False(request.Headers.Contains("X-Api-Key"));
                Assert.Equal("nzbdavex.test", request.RequestUri.Host);
                var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query);
                Assert.Equal("health_recovery_target", query["mode"].ToString());
                var runId = Guid.Parse(query["runId"].ToString());
                var challenge = query["challenge"].ToString();
                Assert.Equal(HealthRecoveryTargetProof.Request("test-api-key", runId, challenge),
                    request.Headers.GetValues(HealthRecoveryTargetProof.RequestHeader).Single());
                return Json(JsonSerializer.Serialize(new { status = !WrongTarget,
                    runId = WrongTarget ? null : runId.ToString(),
                    proof = WrongTarget ? null : HealthRecoveryTargetProof.Response("test-api-key", runId, challenge) }));
            }
            Assert.Equal("test-arr-key", request.Headers.GetValues("X-Api-Key").Single());
            if (request.Method == HttpMethod.Delete)
            {
                Assert.StartsWith(Sonarr ? "/api/v3/episodefile/" : "/api/v3/moviefile/", path);
                if (BeforeDelete is not null) await BeforeDelete();
                var id = int.Parse(path.Split('/').Last());
                if (id == FailDeleteId) throw new HttpRequestException("Simulated interruption during file deletion");
                Assert.DoesNotContain(id, DeletedIds);
                DeletedIds.Add(id);
                return new(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/api/v3/release", path);
                Posts.Add(await request.Content!.ReadAsStringAsync(ct));
                if (Uncertain) throw new HttpRequestException("Simulated connection loss after remote acceptance");
                return Json("{}");
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            return path switch
            {
                "/api/v3/series" => Json("[{\"id\":1,\"qualityProfileId\":1,\"path\":\"/library/Movie\"}]"),
                "/api/v3/series/1" => Json("{\"id\":1,\"qualityProfileId\":1,\"path\":\"/library/Movie\"}"),
                "/api/v3/episodefile" => Json(JsonSerializer.Serialize(Files())),
                "/api/v3/episode" => Episodes(request),
                "/api/v3/movie" => Json("[" + Movie() + "]"),
                "/api/v3/movie/1" => Json(Movie()),
                "/api/v3/moviefile/7" => HasOriginal(7) ? Json(FileJson) : new(HttpStatusCode.NotFound),
                "/api/v3/qualityprofile/1" => Json(ProfileJson.Replace("\"minFormatScore\":50", "\"minFormatScore\":" + ProfileMinimum)),
                "/api/v3/config/downloadclient" => Json("{\"enableCompletedDownloadHandling\":true,\"autoRedownloadFailed\":true,\"autoRedownloadFailedFromInteractiveSearch\":true}"),
                "/api/v3/downloadclient" => Json("[{\"id\":5,\"enable\":true,\"implementation\":\"Sabnzbd\",\"fields\":[{\"name\":\"apiKey\",\"value\":\"********\"},{\"name\":\"host\",\"value\":\"nzbdavex.test\"},{\"name\":\"port\",\"value\":3000},{\"name\":\"" + (Sonarr ? "tvCategory" : "movieCategory") + "\",\"value\":\"" + Category + "\"}]}]"),
                "/api/v3/release" => Releases(request),
                "/api/v3/history" => Json(JsonSerializer.Serialize(new { records = History() })),
                "/api/v3/queue" => Json("{\"totalRecords\":0,\"records\":[]}"),
                _ => throw new InvalidOperationException("Unexpected fake Arr path: " + path),
            };
        }
        private string Movie() => Imported
            ? "{\"id\":1,\"qualityProfileId\":1,\"movieFile\":{\"id\":8,\"path\":\"/library/Movie/new.mkv\"}}"
            : "{\"id\":1,\"qualityProfileId\":1,\"movieFile\":" + (HasOriginal(7) ? FileJson : "null") + "}";
        private HttpResponseMessage Releases(HttpRequestMessage request)
        {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query);
            _searchedPack = Sonarr && query.ContainsKey("seasonNumber");
            _searchedEpisodes = _searchedPack ? [12, 13] : Sonarr ? [int.Parse(query["episodeId"].ToString())] : [12];
            Assert.Equal(Sonarr ? _searchedPack ? "?seriesId=1&seasonNumber=1" : "?episodeId=" + _searchedEpisodes[0] : "?movieId=1", request.RequestUri.Query);
            if (NoCandidates) return Json("[]");
            void Map(JsonObject n)
            {
                n["approved"] = true; n["rejected"] = false; n["rejections"] = new JsonArray();
                if (!Sonarr) return;
                n["mappedSeriesId"] = 1; n["episodeRequested"] = true;
                n["mappedEpisodeInfo"] = JsonSerializer.SerializeToNode(_searchedEpisodes.Select(id => new { id }));
                n["mappedSeasonNumber"] = 1; n["fullSeason"] = _searchedPack;
            }
            var wrongScope = Release("Wrong.Scope", n => { Map(n); n["fullSeason"] = !_searchedPack;
                n["mappedEpisodeInfo"] = JsonSerializer.SerializeToNode(new[] { new { id = 12 } }); });
            return Json(JsonSerializer.Serialize(OnlyEpisode ? new[] { wrongScope } : Sonarr
                ? new[] { Release(Pack && !_searchedPack ? "House.S01" : "Original.Release", Map), wrongScope, Release(CandidateTitle, Map) }
                : new[] { Release("Original.Release", Map), Release(CandidateTitle, Map) }));
        }
        private JsonElement[] Files()
        {
            JsonElement File(int id, string path)
            {
                var node = JsonNode.Parse(FileJson)!; node["id"] = id; node["path"] = path;
                if (id is 9 or 10) node["customFormatScore"] = OtherEpisodeScore;
                return JsonSerializer.SerializeToElement(node);
            }
            var files = new List<JsonElement>();
            var first = CurrentFileId(12);
            if (first != 0) files.Add(File(first, first == 7 ? MovieTarget.LinkPath : "/library/Movie/new.mkv"));
            var second = CurrentFileId(13);
            if (Pack && second != 0) files.Add(File(second, second == 9 ? "/library/Movie/second.mkv" : "/library/Movie/new-second.mkv"));
            return files.ToArray();
        }
        private HttpResponseMessage Episodes(HttpRequestMessage request)
        {
            var episodes = (Pack ? new[] { 12, 13 } : new[] { 12 }).Select(id => new
            { id, seriesId = 1, episodeFileId = CurrentFileId(id), seasonNumber = 1, episodeNumber = id - 11 });
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query);
            if (int.TryParse(query.GetValueOrDefault("episodeFileId"), out var fileId)) episodes = episodes.Where(e => e.episodeFileId == fileId);
            return Json(JsonSerializer.Serialize(episodes));
        }
        private object[] History()
        {
            if (!Grabbed) return [];
            var records = new List<object>();
            foreach (var episodeId in _searchedEpisodes)
            {
                records.Add(new { id = episodeId, movieId = 1, seriesId = 1, episodeId, sourceTitle = CandidateTitle, eventType = "grabbed", downloadId = DownloadId, data = new { guid = "new-guid" } });
                if (Imported || (PartialImport && episodeId == _searchedEpisodes[0]))
                    records.Add(new { id = 100 + episodeId, movieId = 1, seriesId = 1, episodeId, sourceTitle = CandidateTitle, eventType = "downloadFolderImported", downloadId = DownloadId });
            }
            return records.ToArray();
        }
        private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value) };
    }
}
