using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.Controllers;
using NzbWebDAV.Api.Controllers.GetHealthCheckHistory;
using NzbWebDAV.Api.Controllers.HealthRecoveries;
using NzbWebDAV.Clients.RadarrSonarr;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Services;
using static NzbWebDAV.Database.Models.HealthCheckResult;

namespace NzbWebDAV.Tests.Api;

public class HealthRecoveryPreviewTests
{
    [Fact]
    public async Task SeasonPreviewUsesLatestVerdictsAndPreservesUncheckedAndUnverifiedFiles()
    {
        await using var fixture = await Fixture.Create();
        var (broken, failure) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        var (rechecked, oldFailure) = await fixture.AddFile("Show.S22E13.mkv", HealthResult.Unhealthy);
        var healthy = await fixture.AddResult(rechecked, HealthResult.Healthy);
        var (unknown, _) = await fixture.AddFile("Show.S22E14.mkv", HealthResult.Unverified);
        var (uncheckedFile, _) = await fixture.AddFile("Show.S22E15.mkv");
        var (foreign, _) = await fixture.AddFile("Show.S22E16.mkv", HealthResult.Unhealthy, Guid.NewGuid());

        var preview = await fixture.Service.PreviewAsync(fixture.Db, failure!.Id, default);

        Assert.True(preview.CanReplaceSeason);
        Assert.True(preview.IsSeasonPack);
        Assert.Equal(4, preview.TotalEpisodes);
        Assert.Equal(1, preview.DamagedEpisodes);
        Assert.Null(preview.SavedScope);
        Assert.Null(preview.PreviousRunId);
        Assert.Equal("Show.S22.nzb", preview.Name);
        Assert.Equal(broken.Id, Assert.Single(preview.Files, x => x.CanRepair).DavItemId);
        Assert.Equal(4, preview.Files.Count);
        Assert.DoesNotContain(preview.Files, x => x.DavItemId == foreign.Id || x.ResultId == oldFailure!.Id);
        Assert.Equal(healthy.Id, preview.Files.Single(x => x.DavItemId == rechecked.Id).ResultId);
        Assert.Equal(HealthResult.Unverified, preview.Files.Single(x => x.DavItemId == unknown.Id).Result);
        Assert.Null(preview.Files.Single(x => x.DavItemId == uncheckedFile.Id).Result);
        Assert.Empty(await fixture.Db.HealthRecoveries.ToListAsync());
    }

    [Fact]
    public async Task PreviewExcludesRetiredAndHistoryFilesAndDoesNotSelectPendingSiblings()
    {
        await using var fixture = await Fixture.Create();
        var (_, failure) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        var (retired, retiredResult) = await fixture.AddFile("Show.S22E13.mkv", HealthResult.Unhealthy);
        var (pending, pendingResult) = await fixture.AddFile("Show.S22E14.mkv", HealthResult.Unhealthy);
        var (history, _) = await fixture.AddFile("Show.S22E15.mkv", HealthResult.Unhealthy);
        history.HistoryItemId = Guid.NewGuid();
        fixture.AddJob(retired, retiredResult!, "Replaced");
        fixture.AddJob(pending, pendingResult!, "Monitoring");
        await fixture.Db.SaveChangesAsync();

        var preview = await fixture.Service.PreviewAsync(fixture.Db, failure!.Id, default);

        Assert.Equal(2, preview.Files.Count);
        Assert.DoesNotContain(preview.Files, x => x.DavItemId == retired.Id || x.DavItemId == history.Id);
        Assert.False(preview.Files.Single(x => x.DavItemId == pending.Id).CanRepair);
        Assert.False(preview.CanReplaceSeason);
        Assert.True(preview.IsSeasonPack);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedDeletionRetryKeepsOriginalMissingFileAndLocksScope(bool seasonPack)
    {
        await using var fixture = await Fixture.Create();
        var (deleted, failure) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        var (_, siblingFailure) = await fixture.AddFile("Show.S22E13.mkv", HealthResult.Unhealthy);
        var (_, siblingHealthy) = await fixture.AddFile("Show.S22E14.mkv", HealthResult.Healthy);
        var job = fixture.AddJob(deleted, failure!, "NoMatch", seasonPack ? "SeasonPack" : "Episode");
        var empty = JsonSerializer.SerializeToElement(new { });
        job.TargetJson = JsonSerializer.Serialize(new HealthRecoveryArrClient.Target(1, 12, "/library/12.mkv",
            "Show.S22", [112], [12], 22, empty, empty, SeasonPack: seasonPack, DeleteBeforeSearch: true,
            SourceItemIds: [deleted.Id]));
        fixture.Db.Items.Remove(deleted);
        await fixture.Db.SaveChangesAsync();

        var preview = await fixture.Service.PreviewAsync(fixture.Db, failure!.Id, default);

        Assert.Equal(seasonPack ? "season-pack" : "episode", preview.SavedScope);
        Assert.Equal(job.RunId, preview.PreviousRunId);
        Assert.Equal(seasonPack, preview.CanReplaceSeason);
        Assert.True(preview.IsSeasonPack);
        var selected = Assert.Single(preview.Files, x => x.CanRepair);
        Assert.Equal(failure.Id, selected.ResultId);
        Assert.Equal(deleted.Id, selected.DavItemId);
        Assert.Contains(preview.Files, x => x.ResultId == siblingFailure!.Id && !x.CanRepair);
        Assert.Contains(preview.Files, x => x.ResultId == siblingHealthy!.Id && !x.CanRepair);
    }

    [Fact]
    public async Task DeletedOrphanCannotBecomeAReplacementWithoutSavedTarget()
    {
        await using var fixture = await Fixture.Create();
        var (deleted, failure) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        fixture.Db.Items.Remove(deleted);
        await fixture.Db.SaveChangesAsync();

        await Assert.ThrowsAsync<BadHttpRequestException>(() => fixture.Service.PreviewAsync(fixture.Db, failure!.Id, default));
        Assert.Empty(await fixture.Db.HealthRecoveries.ToListAsync());
    }

    [Theory]
    [InlineData("SeasonPack")]
    [InlineData("Resolving")]
    public async Task PruneDropsUnstartedRecoveryOfDeletedFileSoSiblingsCanBeRepaired(string scope)
    {
        await using var fixture = await Fixture.Create();
        // A preflight failure saved no target; unlinked cleanup then deleted its file with raw SQL.
        var (orphaned, orphanedFailure) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        var (_, siblingFailure) = await fixture.AddFile("Show.S22E13.mkv", HealthResult.Unhealthy);
        fixture.AddJob(orphaned, orphanedFailure!, "Failed", scope);
        // A saved deletion target must survive cleanup of its file.
        var (saved, savedFailure) = await fixture.AddFile("Other.S01E01.mkv", HealthResult.Unhealthy, Guid.NewGuid());
        var empty = JsonSerializer.SerializeToElement(new { });
        fixture.AddJob(saved, savedFailure!, "NoMatch").TargetJson = JsonSerializer.Serialize(new HealthRecoveryArrClient.Target(
            1, 11, "/library/11.mkv", "Other.S01", [111], [1], 1, empty, empty, DeleteBeforeSearch: true, SourceItemIds: [saved.Id]));
        await fixture.Db.SaveChangesAsync();
        foreach (var id in new[] { orphaned.Id, saved.Id })
            await fixture.Db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM DavItems WHERE Id = {id}");
        fixture.Db.ChangeTracker.Clear();

        await Assert.ThrowsAsync<BadHttpRequestException>(() => fixture.Service.EnqueueBatchAsync(
            fixture.Db, siblingFailure!.Id, [siblingFailure.Id], "episode", null, default));
        Assert.Equal(1, await fixture.Service.PruneOrphanedAsync(fixture.Db, default));

        Assert.Equal(saved.Id, Assert.Single(await fixture.Db.HealthRecoveries.AsNoTracking().ToListAsync()).DavItemId);
        var preview = await fixture.Service.PreviewAsync(fixture.Db, siblingFailure.Id, default);
        Assert.Equal(siblingFailure.Id, Assert.Single(preview.Files, x => x.CanRepair).ResultId);
        var queued = Assert.Single(await fixture.Service.EnqueueBatchAsync(
            fixture.Db, siblingFailure.Id, [siblingFailure.Id], "episode", null, default));
        Assert.Equal("Queued", queued.State);
    }

    [Theory]
    [InlineData(HealthResult.Unhealthy)]
    [InlineData(HealthResult.Unverified)]
    [InlineData(HealthResult.Healthy)]
    public async Task RetryWithoutSavedTargetFollowsTheLatestConfirmedFailure(HealthResult recheck)
    {
        await using var fixture = await Fixture.Create();
        // The details panel retries with the job's original check; a background recheck has since superseded it.
        var (item, attempted) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        await fixture.AddFile("Show.S22E13.mkv", HealthResult.Unhealthy);
        var failedRun = fixture.AddJob(item, attempted!, "Failed").RunId;
        await fixture.Db.SaveChangesAsync();
        var latest = await fixture.AddResult(item, recheck);

        if (recheck != HealthResult.Unhealthy)
        {
            await Assert.ThrowsAsync<BadHttpRequestException>(() => fixture.Service.PreviewAsync(fixture.Db, attempted!.Id, default));
            return;
        }
        var preview = await fixture.Service.PreviewAsync(fixture.Db, attempted!.Id, default);

        Assert.Equal(latest.Id, preview.ResultId);
        Assert.Equal(failedRun, preview.PreviousRunId);
        Assert.Contains(preview.Files, x => x.ResultId == latest.Id && x.CanRepair);
        // The frontend submits the preview's result, as the row's episode repair does.
        var retried = Assert.Single(await fixture.Service.EnqueueBatchAsync(
            fixture.Db, preview.ResultId, [preview.ResultId], "episode", preview.PreviousRunId, default));
        Assert.Equal(("Queued", latest.Id), (retried.State, retried.ResultId));
        Assert.NotEqual(failedRun, retried.RunId);
    }

    [Fact]
    public async Task OldFailureCannotOfferRepairAfterSuccessfulRecheck()
    {
        await using var fixture = await Fixture.Create();
        var (item, failure) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        await fixture.AddResult(item, HealthResult.Healthy);

        await Assert.ThrowsAsync<BadHttpRequestException>(() => fixture.Service.PreviewAsync(fixture.Db, failure!.Id, default));
    }

    [Theory]
    [InlineData("Show.S22E12.nzb")]
    [InlineData("Movie.2025.nzb")]
    public async Task NonSeasonSourceDoesNotOfferWholeSeasonReplacement(string name)
    {
        await using var fixture = await Fixture.Create(name);
        var (_, failure) = await fixture.AddFile("file.mkv", HealthResult.Unhealthy);
        var preview = await fixture.Service.PreviewAsync(fixture.Db, failure!.Id, default);
        Assert.False(preview.CanReplaceSeason);
        Assert.False(preview.IsSeasonPack);
    }

    [Fact]
    public async Task EpisodeCountsDeduplicateEncodesAndExpandRangesWithoutCountingSubtitles()
    {
        await using var fixture = await Fixture.Create();
        var (_, failure) = await fixture.AddFile("Show.S22E01-E03.mkv", HealthResult.Unhealthy);
        await fixture.AddFile("Show.S22E02.1080p.mkv", HealthResult.Unhealthy);
        await fixture.AddFile("Show.S22E03.720p.mkv", HealthResult.Healthy);
        await fixture.AddFile("Show.S22E04.mkv", HealthResult.Healthy);
        await fixture.AddFile("Show.S22E05.mkv", HealthResult.Unverified);
        await fixture.AddFile("Show.S22E06.mkv");
        var (subtitle, _) = await fixture.AddFile("Show.S22E07.srt", HealthResult.Unhealthy);
        await fixture.AddFile("Show.S23E01.mkv", HealthResult.Healthy);
        await fixture.AddFile("obfuscated-a.mkv", HealthResult.Unhealthy);
        await fixture.AddFile("obfuscated-b.mp4", HealthResult.Unverified);

        var preview = await fixture.Service.PreviewAsync(fixture.Db, failure!.Id, default);

        Assert.Equal(9, preview.TotalEpisodes);
        Assert.Equal(4, preview.DamagedEpisodes);
        Assert.False(preview.Files.Single(x => x.DavItemId == subtitle.Id).CanRepair);
    }

    [Fact]
    public async Task SavedSeasonTargetIdentifiesPackWhenOriginalNameIsUnavailable()
    {
        await using var fixture = await Fixture.Create("obfuscated.nzb");
        var (deleted, failure) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        var job = fixture.AddJob(deleted, failure!, "NoMatch", "SeasonPack");
        job.TargetJson = SavedTarget(job, true);
        fixture.Db.Items.Remove(deleted);
        await fixture.Db.SaveChangesAsync();

        var preview = await fixture.Service.PreviewAsync(fixture.Db, failure!.Id, default);

        Assert.True(preview.IsSeasonPack);
        Assert.True(preview.CanReplaceSeason);
        Assert.Equal("season-pack", preview.SavedScope);
        Assert.Equal(1, preview.TotalEpisodes);
        Assert.Equal(1, preview.DamagedEpisodes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GroupedStatusReturnsEachEpisodeRecoveryWithItsOwnAnchor(bool cleanedUp)
    {
        await using var fixture = await Fixture.Create();
        var (first, firstFailure) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        var (second, secondFailure) = await fixture.AddFile("Show.S22E13.mkv", HealthResult.Unhealthy);
        fixture.AddJob(first, firstFailure!, "Monitoring");
        fixture.AddJob(second, secondFailure!, "NoMatch");
        if (cleanedUp) fixture.Db.Items.RemoveRange(first, second);
        await fixture.Db.SaveChangesAsync();

        var response = await fixture.Get($"?itemIds={first.Id}");

        var items = response.GetProperty("Items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Contains(items, x => x.GetProperty("DavItemId").GetGuid() == first.Id
            && x.GetProperty("ResultId").GetGuid() == firstFailure!.Id);
        Assert.Contains(items, x => x.GetProperty("DavItemId").GetGuid() == second.Id
            && x.GetProperty("ResultId").GetGuid() == secondFailure!.Id);
    }

    [Theory]
    [InlineData("Monitoring", false)]
    [InlineData("Attention", false)]
    [InlineData("Monitoring", true)]
    [InlineData("Attention", true)]
    [InlineData("NoMatch", true)]
    public async Task GroupOffersNewSiblingRepairWithoutChangingSavedRecovery(string state, bool cleanedUp)
    {
        await using var fixture = await Fixture.Create();
        var (original, originalFailure) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        var existing = fixture.AddJob(original, originalFailure!, state);
        existing.TargetJson = SavedTarget(existing, false);
        var savedTarget = existing.TargetJson;
        var savedRun = existing.RunId;
        if (cleanedUp) fixture.Db.Items.Remove(original);
        var (sibling, siblingFailure) = await fixture.AddFile("Show.S22E13.mkv", HealthResult.Unhealthy);
        await fixture.Db.SaveChangesAsync();

        var anchor = await HealthCheckQueries.IssueResults(fixture.Db.HealthCheckResults).SingleAsync();
        var page = await GetHealthCheckHistoryController.EnrichIssueGroups(
            [new(anchor.Id, anchor.CreatedAt, anchor.DavItemId, anchor.Path, anchor.Result,
                anchor.RepairStatus, anchor.Message, anchor.Details, null, null)],
            fixture.Db.Items, fixture.Db.HealthCheckResults, recoveries: fixture.Db.HealthRecoveries);
        var row = Assert.Single(page);
        Assert.Equal(originalFailure!.Id, row.Id);
        Assert.Equal(fixture.Source, row.NzbBlobId);
        Assert.Equal(siblingFailure!.Id, row.IssueGroup!.NewRecoveryResultId);
        var serialized = JsonSerializer.SerializeToElement(row.IssueGroup, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(siblingFailure.Id, serialized.GetProperty("newRecoveryResultId").GetGuid());

        var resultId = row.IssueGroup.NewRecoveryResultId!.Value;
        var preview = await fixture.Service.PreviewAsync(fixture.Db, resultId, default);
        Assert.Null(preview.SavedScope);
        Assert.Null(preview.PreviousRunId);
        Assert.False(preview.CanReplaceSeason);
        Assert.Equal(sibling.Id, Assert.Single(preview.Files, x => x.CanRepair).DavItemId);
        var created = Assert.Single(await fixture.Service.EnqueueBatchAsync(fixture.Db, resultId,
            [resultId], "episode", null, default));

        Assert.Equal(sibling.Id, created.DavItemId);
        Assert.Equal(siblingFailure.Id, created.ResultId);
        Assert.Equal("Episode", created.Scope);
        Assert.Equal("Queued", created.State);
        var preserved = await fixture.Db.HealthRecoveries.AsNoTracking().SingleAsync(x => x.DavItemId == original.Id);
        Assert.Equal(savedRun, preserved.RunId);
        Assert.Equal(savedTarget, preserved.TargetJson);
        Assert.Equal(state, preserved.State);
        Assert.Equal(originalFailure.Id, preserved.ResultId);
    }

    [Fact]
    public async Task PreviewApiReturnsReadOnlySelectionBeforeStatusQuery()
    {
        await using var fixture = await Fixture.Create();
        var (_, failure) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);

        var response = await fixture.Get($"?previewResultId={failure!.Id}&itemIds=not-a-guid");

        Assert.True(response.GetProperty("Status").GetBoolean());
        Assert.Equal(failure.Id, response.GetProperty("Preview").GetProperty("ResultId").GetGuid());
        Assert.Empty(await fixture.Db.HealthRecoveries.ToListAsync());
    }

    [Theory]
    [InlineData("{\"ResultId\":\"not-a-guid\"}")]
    [InlineData("{\"ResultId\":\"00000000-0000-0000-0000-000000000001\",\"ResultIds\":[\"invalid\"]}")]
    [InlineData("{")]
    public async Task MalformedSelectionReturnsBadRequestWithoutChangingQueue(string body)
    {
        await using var fixture = await Fixture.Create();
        await Assert.ThrowsAsync<BadHttpRequestException>(() => fixture.Request(HttpMethods.Post, "", body));
        Assert.Empty(await fixture.Db.HealthRecoveries.ToListAsync());
    }

    [Fact]
    public async Task BatchApiReturnsActualOwnersForEachSelectedEpisode()
    {
        await using var fixture = await Fixture.Create();
        var (first, firstFailure) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        var (second, secondFailure) = await fixture.AddFile("Show.S22E13.mkv", HealthResult.Unhealthy);
        var command = new HealthRecoveriesController.Command(firstFailure!.Id, Scope: "episode",
            ResultIds: [firstFailure.Id, secondFailure!.Id]);

        var response = await fixture.Request(HttpMethods.Post, "", JsonSerializer.Serialize(command));

        var jobs = response.GetProperty("Items").EnumerateArray().ToArray();
        Assert.Equal(2, jobs.Length);
        Assert.Equal(first.Id, response.GetProperty("Recovery").GetProperty("DavItemId").GetGuid());
        Assert.Contains(jobs, job => job.GetProperty("DavItemId").GetGuid() == second.Id
            && job.GetProperty("ResultId").GetGuid() == secondFailure.Id);
        Assert.Equal(2, await fixture.Db.HealthRecoveries.CountAsync());
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("foreign")]
    [InlineData("healthy")]
    public async Task InvalidBatchMemberRejectsTheEntireSelection(string kind)
    {
        await using var fixture = await Fixture.Create();
        var (_, first) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        var (secondFile, second) = await fixture.AddFile("Show.S22E13.mkv",
            kind == "healthy" ? HealthResult.Healthy : HealthResult.Unhealthy,
            kind == "foreign" ? Guid.NewGuid() : null);
        if (kind == "stale") await fixture.AddResult(secondFile, HealthResult.Unverified);

        await Assert.ThrowsAsync<BadHttpRequestException>(() => fixture.Service.EnqueueBatchAsync(fixture.Db,
            first!.Id, [first.Id, second!.Id], "episode", null, default));

        Assert.Empty(await fixture.Db.HealthRecoveries.ToListAsync());
    }

    [Fact]
    public async Task FreshAnchorMayBeDeselectedWhileAnotherFailedEpisodeIsQueued()
    {
        await using var fixture = await Fixture.Create();
        var (_, anchor) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        var (selected, selectedResult) = await fixture.AddFile("Show.S22E13.mkv", HealthResult.Unhealthy);

        var jobs = await fixture.Service.EnqueueBatchAsync(fixture.Db, anchor!.Id,
            [selectedResult!.Id], "episode", null, default);

        Assert.Equal(selected.Id, Assert.Single(jobs).DavItemId);
        Assert.Equal(selectedResult.Id, (await fixture.Db.HealthRecoveries.SingleAsync()).ResultId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedRetryCannotDeselectItsOriginalFileOrSwitchScope(bool switchScope)
    {
        await using var fixture = await Fixture.Create();
        var (original, anchor) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        var (_, sibling) = await fixture.AddFile("Show.S22E13.mkv", HealthResult.Unhealthy);
        var job = fixture.AddJob(original, anchor!, "NoMatch");
        job.TargetJson = SavedTarget(job, false);
        fixture.Db.Items.Remove(original);
        await fixture.Db.SaveChangesAsync();
        var runId = job.RunId;

        await Assert.ThrowsAsync<BadHttpRequestException>(() => fixture.Service.EnqueueBatchAsync(fixture.Db,
            anchor!.Id, [switchScope ? anchor.Id : sibling!.Id], switchScope ? "season-pack" : "episode", runId, default));

        var saved = await fixture.Db.HealthRecoveries.AsNoTracking().SingleAsync();
        Assert.Equal(runId, saved.RunId);
        Assert.Equal("NoMatch", saved.State);
    }

    [Theory]
    [InlineData(false, "Failed")]
    [InlineData(false, "NoMatch")]
    [InlineData(true, "Failed")]
    [InlineData(true, "NoMatch")]
    public async Task FailedSavedScopeBlocksAnOverlappingSiblingScope(bool existingSeason, string state)
    {
        await using var fixture = await Fixture.Create();
        var (original, originalResult) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        var (_, selected) = await fixture.AddFile("Show.S22E13.mkv", HealthResult.Unhealthy);
        var prior = fixture.AddJob(original, originalResult!, state, existingSeason ? "SeasonPack" : "Episode");
        prior.TargetJson = SavedTarget(prior, existingSeason);
        await fixture.Db.SaveChangesAsync();

        await Assert.ThrowsAsync<BadHttpRequestException>(() => fixture.Service.EnqueueBatchAsync(fixture.Db,
            selected!.Id, [selected.Id], existingSeason ? "episode" : "season-pack", null, default));

        Assert.Equal(prior.DavItemId, (await fixture.Db.HealthRecoveries.SingleAsync()).DavItemId);
    }

    [Fact]
    public async Task QueueLimitFailureAfterFirstEnqueueRollsBackTheEntireBatch()
    {
        await using var fixture = await Fixture.Create();
        var (firstFile, first) = await fixture.AddFile("Show.S22E12.mkv", HealthResult.Unhealthy);
        var (secondFile, second) = await fixture.AddFile("Show.S22E13.mkv", HealthResult.Unhealthy);
        fixture.Db.HealthRecoveries.AddRange(Enumerable.Range(0, 99).Select(_ => new HealthRecovery
            { DavItemId = Guid.NewGuid(), State = "Queued", Scope = "Episode" }));
        await fixture.Db.SaveChangesAsync();

        await Assert.ThrowsAsync<BadHttpRequestException>(() => fixture.Service.EnqueueBatchAsync(fixture.Db,
            first!.Id, [first.Id, second!.Id], "episode", null, default));

        Assert.Equal(99, await fixture.Db.HealthRecoveries.CountAsync());
        Assert.False(await fixture.Db.HealthRecoveries.AnyAsync(x => x.DavItemId == firstFile.Id || x.DavItemId == secondFile.Id));
    }

    [Fact]
    public async Task DismissRemovesStoppedRecoveryAndHidesAnOrphanedIssue()
    {
        await using var fixture = await Fixture.Create("Movie.2026.nzb");
        var (file, result) = await fixture.AddFile("Movie.2026.mkv", HealthResult.Unhealthy);
        var job = fixture.AddJob(file, result!, "Attention", "Movie");
        job.TargetJson = SavedTarget(job, false);
        await fixture.Db.SaveChangesAsync();
        fixture.Db.Items.Remove(file);
        await fixture.Db.SaveChangesAsync();

        Assert.Single(await HealthCheckQueries.IssueResults(fixture.Db.HealthCheckResults).ToListAsync());
        var response = await fixture.Request(HttpMethods.Post, "",
            JsonSerializer.Serialize(new { action = "dismiss", resultId = result!.Id, previousRunId = job.RunId }));

        Assert.True(response.GetProperty("Dismissed").GetBoolean());
        Assert.Empty(await fixture.Db.HealthRecoveries.ToListAsync());
        Assert.Empty(await HealthCheckQueries.IssueResults(fixture.Db.HealthCheckResults).ToListAsync());
        Assert.Single(await fixture.Db.HealthCheckResults.ToListAsync());
    }

    [Fact]
    public async Task DismissRejectsAStaleRecoveryRun()
    {
        await using var fixture = await Fixture.Create("Movie.2026.nzb");
        var (file, result) = await fixture.AddFile("Movie.2026.mkv", HealthResult.Unhealthy);
        var job = fixture.AddJob(file, result!, "Attention", "Movie");
        await fixture.Db.SaveChangesAsync();

        await Assert.ThrowsAsync<BadHttpRequestException>(() => fixture.Service.DismissAsync(
            fixture.Db, result!.Id, Guid.NewGuid(), default));
        Assert.Equal(job.RunId, (await fixture.Db.HealthRecoveries.SingleAsync()).RunId);
    }

    private static string SavedTarget(HealthRecovery job, bool seasonPack)
    {
        var empty = JsonSerializer.SerializeToElement(new { });
        return JsonSerializer.Serialize(new HealthRecoveryArrClient.Target(1, 12, "/library/12.mkv",
            "Show.S22", [112], [12], 22, empty, empty, SeasonPack: seasonPack, DeleteBeforeSearch: true,
            SourceItemIds: [job.DavItemId]));
    }

    private sealed class Fixture(SqliteConnection connection, DavDatabaseContext db, ConfigManager config) : IAsyncDisposable
    {
        public DavDatabaseContext Db => db;
        public Guid Source { get; } = Guid.NewGuid();
        public HealthRecoveryService Service { get; } = new(config);

        public static async Task<Fixture> Create(string name = "Show.S22.nzb")
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var config = new ConfigManager();
            config.UpdateValues([
                new() { ConfigName = "media.library-dir", ConfigValue = "/library" },
                new() { ConfigName = "arr.instances", ConfigValue = "{\"SonarrInstances\":[{\"Host\":\"http://arr.test\",\"ApiKey\":\"test-arr-key\"}]}" },
            ]);
            var fixture = new Fixture(connection, db, config);
            db.NzbNames.Add(new NzbName { Id = fixture.Source, FileName = name });
            await db.SaveChangesAsync();
            return fixture;
        }

        public async Task<(DavItem File, HealthCheckResult? Result)> AddFile(string name, HealthResult? health = null, Guid? source = null)
        {
            var file = new DavItem { Id = Guid.NewGuid(), IdPrefix = "test", Name = name, Path = "/content/Show.S22/" + name,
                Type = DavItem.ItemType.UsenetFile, NzbBlobId = source ?? Source };
            db.Items.Add(file);
            await db.SaveChangesAsync();
            return (file, health is { } result ? await AddResult(file, result) : null);
        }

        public async Task<HealthCheckResult> AddResult(DavItem item, HealthResult health)
        {
            var result = new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = item.Id, Path = item.Path,
                Result = health, CreatedAt = DateTimeOffset.FromUnixTimeSeconds(12345) };
            db.HealthCheckResults.Add(result);
            await db.SaveChangesAsync();
            return result;
        }

        public HealthRecovery AddJob(DavItem item, HealthCheckResult result, string state, string scope = "Episode")
        {
            var job = new HealthRecovery { DavItemId = item.Id, ResultId = result.Id, SourceNzbId = Source,
                State = state, Scope = scope, RunId = Guid.NewGuid() };
            db.HealthRecoveries.Add(job);
            return job;
        }

        public Task<JsonElement> Get(string query) => Request(HttpMethods.Get, query);

        public async Task<JsonElement> Request(string method, string query, string? body = null)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = method;
            context.Request.QueryString = new QueryString(query);
            if (body is not null)
            {
                context.Request.ContentType = "application/json";
                context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            }
            var controller = new HealthRecoveriesController(new DavDatabaseClient(db), Service)
            {
                ControllerContext = new ControllerContext { HttpContext = context },
            };
            var handler = typeof(HealthRecoveriesController).GetMethod("HandleRequest", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var response = Assert.IsType<OkObjectResult>(await (Task<IActionResult>)handler.Invoke(controller, null)!);
            return JsonSerializer.SerializeToElement(response.Value);
        }

        public async ValueTask DisposeAsync()
        {
            Service.Dispose();
            await db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
