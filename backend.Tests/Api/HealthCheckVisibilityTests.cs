using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.Controllers;
using NzbWebDAV.Api.Controllers.GetHealthCheckHistory;
using NzbWebDAV.Api.Controllers.GetHealthCheckQueue;
using NzbWebDAV.Api.SabControllers;
using NzbWebDAV.Database.Models;
using static NzbWebDAV.Database.Models.HealthCheckResult;

namespace NzbWebDAV.Tests.Api;

public class HealthCheckVisibilityTests
{
    [Fact]
    public async Task SuccessfulRecheckClearsEarlierFailureEvenWithinTheSameSecond()
    {
        await using var db = await TestDatabase.Create();
        var item = await db.AddFile("recovered");
        await db.AddResult(item, HealthResult.Unhealthy, "ffffffff-ffff-ffff-ffff-ffffffffffff");
        var success = await db.AddResult(item, HealthResult.Healthy, "00000000-0000-0000-0000-000000000001");

        Assert.Empty(await HealthCheckQueries.VisibleResults(db.Results, false).ToListAsync());
        Assert.Empty(await HealthCheckQueries.VisibleFiles(db.Items, db.Results, false).ToListAsync());
        Assert.Equal(success.Id, (await HealthCheckQueries.VisibleResults(db.Results, true).SingleAsync()).Id);
        Assert.Equal(item.Id, (await HealthCheckQueries.VisibleFiles(db.Items, db.Results, true).SingleAsync()).Id);
        Assert.Equal(2, await db.Results.CountAsync()); // Preserve history for aggregate statistics.
    }

    [Fact]
    public async Task NewFailureReappearsAndRepeatedFailuresProduceOneLatestEntry()
    {
        await using var db = await TestDatabase.Create();
        var item = await db.AddFile("failing");
        await db.AddResult(item, HealthResult.Healthy);
        await db.AddResult(item, HealthResult.Unhealthy);
        var latest = await db.AddResult(item, HealthResult.Unverified);

        Assert.Equal(latest.Id, (await HealthCheckQueries.VisibleResults(db.Results, false).SingleAsync()).Id);
        Assert.Equal(item.Id, (await HealthCheckQueries.VisibleFiles(db.Items, db.Results, false).SingleAsync()).Id);
    }

    [Fact]
    public async Task FilteringPrecedesPageLimitsOffsetsAndCounts()
    {
        await using var db = await TestDatabase.Create();
        var healthy = await db.AddFile("a-healthy");
        var failed = await db.AddFile("b-failed");
        var unverified = await db.AddFile("c-unverified");
        var uncheckedItem = await db.AddFile("d-unchecked");
        var failedResult = await db.AddResult(failed, HealthResult.Unhealthy);
        await db.AddResult(unverified, HealthResult.Unverified);
        await db.AddResult(healthy, HealthResult.Healthy, seconds: 5);

        var files = HealthCheckQueries.VisibleFiles(db.Items, db.Results, false);
        Assert.Equal(3, await files.CountAsync());
        Assert.Equal(unverified.Id, (await files.OrderBy(x => x.Name).Skip(1).Take(1).SingleAsync()).Id);
        Assert.Contains(await files.ToListAsync(), x => x.Id == uncheckedItem.Id);
        Assert.Equal(4, await HealthCheckQueries.VisibleFiles(db.Items, db.Results, true).CountAsync());

        var results = HealthCheckQueries.VisibleResults(db.Results, false);
        Assert.Equal(2, await results.CountAsync());
        Assert.Equal(failedResult.Id, (await results.OrderBy(x => x.Path).Take(1).SingleAsync()).Id);
        Assert.Equal(3, await HealthCheckQueries.VisibleResults(db.Results, true).CountAsync());
    }

    [Fact]
    public async Task ConfirmedReplacementsMoveToDedicatedListWithoutRewritingFailure()
    {
        await using var db = await TestDatabase.Create();
        var repaired = await db.AddFile("repaired");
        var completed = await db.AddResult(repaired, HealthResult.Unhealthy);
        completed.RepairStatus = RepairAction.Replaced;
        db.Recoveries.Add(new HealthRecovery { DavItemId = repaired.Id, ResultId = completed.Id,
            SourceNzbId = Guid.NewGuid(), State = "Replaced" });
        completed.Message = "Confirmed missing article. Replacement needs attention.";
        var pending = await db.AddFile("pending");
        var failure = await db.AddResult(pending, HealthResult.Unhealthy);
        // Old destructive repair attempts are not proof of a verified replacement.
        failure.RepairStatus = RepairAction.Repaired;
        await db.SaveChangesAsync();

        Assert.Equal(failure.Id, (await HealthCheckQueries.VisibleResults(db.Results, false).SingleAsync()).Id);
        var replacements = HealthCheckQueries.RepairedResults(db.Results, db.Recoveries);
        Assert.Equal(1, await replacements.CountAsync());
        Assert.Equal(completed.Id, (await replacements.OrderBy(x => x.CreatedAt).Take(1).SingleAsync()).Id);
        Assert.Empty(await replacements.OrderBy(x => x.CreatedAt).Skip(1).Take(1).ToListAsync());
        Assert.Equal(2, await HealthCheckQueries.VisibleResults(db.Results, true).CountAsync());
        Assert.Equal(HealthResult.Unhealthy, completed.Result);
        Assert.Contains("missing article", completed.Message);

        db.Items.Remove(repaired); // History remains visible after archived file cleanup.
        await db.SaveChangesAsync();
        Assert.Equal(completed.Id, (await replacements.SingleAsync()).Id);
    }

    [Fact]
    public async Task SeasonPackAppearsOnceBeforeCountingAndPagingEvenAfterFileCleanup()
    {
        await using var db = await TestDatabase.Create();
        var source = Guid.NewGuid();
        var episodes = new List<DavItem>();
        HealthCheckResult? anchor = null;
        for (var episode = 1; episode <= 5; episode++)
        {
            var file = await db.AddFile($"House.S08/episode-{episode}");
            file.NzbBlobId = source;
            episodes.Add(file);
            var result = await db.AddResult(file, HealthResult.Unhealthy, seconds: episode);
            result.RepairStatus = RepairAction.Replaced;
            anchor ??= result;
        }
        db.Recoveries.Add(new HealthRecovery { DavItemId = episodes[0].Id, ResultId = anchor!.Id,
            SourceNzbId = source, State = "Replaced" });
        // Identical display name, different NZB: must remain a separate recovery.
        var other = await db.AddFile("House.S08/episode-1");
        var otherResult = await db.AddResult(other, HealthResult.Unhealthy, seconds: 10);
        otherResult.RepairStatus = RepairAction.Replaced;
        db.Recoveries.Add(new HealthRecovery { DavItemId = other.Id, ResultId = otherResult.Id,
            SourceNzbId = Guid.NewGuid(), State = "Replaced" });
        var partial = await db.AddFile("partial");
        var partialResult = await db.AddResult(partial, HealthResult.Unhealthy);
        db.Recoveries.Add(new HealthRecovery { DavItemId = partial.Id, ResultId = partialResult.Id,
            SourceNzbId = Guid.NewGuid(), State = "Partial" });
        await db.SaveChangesAsync();

        var query = HealthCheckQueries.RepairedResults(db.Results, db.Recoveries);
        Assert.Equal(2, await query.CountAsync());
        Assert.Equal(otherResult.Id, (await query.OrderByDescending(x => x.CreatedAt).Take(1).SingleAsync()).Id);
        Assert.Equal(anchor.Id, (await query.OrderByDescending(x => x.CreatedAt).Skip(1).Take(1).SingleAsync()).Id);
        db.Items.RemoveRange(episodes);
        await db.SaveChangesAsync();
        Assert.Equal(2, await query.CountAsync());
        Assert.Contains(await query.ToListAsync(), x => x.Id == anchor.Id);
    }

    [Fact]
    public async Task IssuesGroupByNzbBeforePagingAndAggregateAllRecordedArticles()
    {
        await using var db = await TestDatabase.Create();
        var source = Guid.NewGuid();
        var first = await db.AddFile("House.S07/episode-1");
        var second = await db.AddFile("House.S07/episode-2");
        var unverified = await db.AddFile("House.S07/episode-3");
        first.NzbBlobId = second.NzbBlobId = unverified.NzbBlobId = source;
        for (var i = 0; i < 60; i++)
        {
            await db.AddResult(first, HealthResult.Unhealthy, seconds: i, article: $"article-{i}@provider");
        }
        var older = await db.AddResult(second, HealthResult.Unhealthy, seconds: 65);
        older.Message = "Confirmed missing article: older@article.example. File retained; replacement needs attention.";
        var anchor = await db.AddResult(second, HealthResult.Unhealthy, seconds: 70,
            article: "article-0@provider"); // repeated across episodes
        await db.AddResult(unverified, HealthResult.Unverified, seconds: 80);
        // Same title from a different NZB must not be merged.
        var separate = await db.AddFile("House.S07/episode-1");
        separate.NzbBlobId = Guid.NewGuid();
        await db.AddResult(separate, HealthResult.Unhealthy, seconds: 90);
        var healthy = await db.AddFile("healthy");
        await db.AddResult(healthy, HealthResult.Unhealthy);
        await db.AddResult(healthy, HealthResult.Healthy);
        await db.SaveChangesAsync();

        var query = HealthCheckQueries.IssueResults(db.Results);
        Assert.Equal(2, await query.CountAsync());
        var row = await query.OrderByDescending(x => x.CreatedAt).Skip(1).Take(1).SingleAsync();
        Assert.Equal(anchor.Id, row.Id); // Confirmed failure wins over a newer unverified sibling.
        var page = new List<HealthCheckHistoryItem> { new(row.Id, row.CreatedAt, row.DavItemId,
            row.Path, row.Result, row.RepairStatus, row.Message, row.Details, null, null) };
        var enriched = await GetHealthCheckHistoryController.EnrichIssueGroups(page, db.Items, db.Results);
        var group = Assert.Single(enriched).IssueGroup!;
        Assert.Equal(61, group.ConfirmedMissingArticles); // Not truncated to 50 or latest checks.
        Assert.Equal(62, group.RecordedFailedChecks);
        Assert.Contains("older@article.example", group.Files.Single(x => x.DavItemId == second.Id).MissingArticleIds);
        Assert.Equal(2, group.Files.Count);
        Assert.Equal(3, group.FileIds.Length); // Recheck the whole source, including the unverified sibling.
        Assert.Contains(unverified.Id, group.FileIds);
        Assert.Equal(60, group.Files.Single(x => x.DavItemId == first.Id).MissingArticleIds.Count);
    }

    [Fact]
    public async Task CompleteAndInterruptedScansExposeAllConfirmedArticleIds()
    {
        await using var db = await TestDatabase.Create();
        var file = await db.AddFile("scan");
        file.NzbBlobId = Guid.NewGuid();
        var result = new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = file.Id, Path = file.Path,
            Result = HealthResult.Unverified, Details = new HealthCheckDetails {
                MissingArticleIds = ["first", "second", "first"], ScanComplete = false } };
        db.Results.Add(result);
        await db.SaveChangesAsync();
        var page = new List<HealthCheckHistoryItem> { new(result.Id, result.CreatedAt, file.Id,
            file.Path, result.Result, result.RepairStatus, result.Message, result.Details, null, null) };
        var grouped = await GetHealthCheckHistoryController.EnrichIssueGroups(page, db.Items, db.Results);
        Assert.Equal(2, grouped[0].IssueGroup!.ConfirmedMissingArticles);
        Assert.Equal(["first", "second"], grouped[0].IssueGroup!.Files[0].MissingArticleIds);
        Assert.False(grouped[0].Details!.ScanComplete);
    }

    [Fact]
    public async Task MissingSourceIdentityDoesNotMergeFilesByName()
    {
        await using var db = await TestDatabase.Create();
        var first = await db.AddFile("same-title");
        var second = await db.AddFile("same-title");
        await db.AddResult(first, HealthResult.Unhealthy);
        await db.AddResult(second, HealthResult.Unhealthy);
        await db.SaveChangesAsync();
        Assert.Equal(2, await HealthCheckQueries.IssueResults(db.Results).CountAsync());
    }

    [Fact]
    public async Task RemovedBrokenEpisodeClearsActiveIssueWithoutClaimingHealthyOrReplaced()
    {
        await using var db = await TestDatabase.Create();
        var source = Guid.NewGuid();
        var broken = await db.AddFile("season/episode-12");
        var healthy = await db.AddFile("season/episode-13");
        broken.NzbBlobId = healthy.NzbBlobId = source;
        var failure = await db.AddResult(broken, HealthResult.Unhealthy);
        await db.AddResult(healthy, HealthResult.Healthy);
        Assert.Equal(failure.Id, (await HealthCheckQueries.IssueResults(db.Results).SingleAsync()).Id);

        db.Items.Remove(broken); // Unlinked-file cleanup after an external Sonarr replacement.
        await db.SaveChangesAsync();

        Assert.Empty(await HealthCheckQueries.IssueResults(db.Results).ToListAsync());
        Assert.Equal(healthy.Id, (await db.Items.SingleAsync()).Id);
        var recorded = await HealthCheckQueries.VisibleResults(db.Results, true).SingleAsync(x => x.Id == failure.Id);
        Assert.Equal(HealthResult.Unhealthy, recorded.Result);
        Assert.Equal(RepairAction.None, recorded.RepairStatus);
        Assert.Empty(await HealthCheckQueries.RepairedResults(db.Results, db.Recoveries).ToListAsync());
    }

    [Fact]
    public async Task UnlinkedFailuresAreExcludedBeforeGroupingCountingAndCollectingEvidence()
    {
        await using var db = await TestDatabase.Create();
        var source = Guid.NewGuid();
        var removed = await db.AddFile("season/episode-12");
        var remaining = await db.AddFile("season/episode-13");
        removed.NzbBlobId = remaining.NzbBlobId = source;
        await db.AddResult(removed, HealthResult.Unhealthy, seconds: 10);
        var failure = await db.AddResult(remaining, HealthResult.Unhealthy);
        var orphan = await db.AddFile("movie/unlinked.mkv");
        await db.AddResult(orphan, HealthResult.Unhealthy);
        var skipped = new HashSet<Guid> { removed.Id, orphan.Id };
        await db.SaveChangesAsync();

        var issues = HealthCheckQueries.IssueResults(db.Results, skipped);
        Assert.Equal(1, await issues.CountAsync());
        var row = await issues.OrderByDescending(x => x.CreatedAt).Take(1).SingleAsync();
        Assert.Equal(failure.Id, row.Id);
        var page = await GetHealthCheckHistoryController.EnrichIssueGroups(
            [new(row.Id, row.CreatedAt, row.DavItemId, row.Path, row.Result, row.RepairStatus,
                row.Message, row.Details, source, null)], db.Items, db.Results, skipped: skipped);
        Assert.Equal([remaining.Id], page.Single().IssueGroup!.FileIds);
        Assert.Single(page.Single().IssueGroup!.Files);
        Assert.Equal(3, await HealthCheckQueries.VisibleResults(db.Results, true).CountAsync());
    }

    [Fact]
    public async Task CleanupChoosesRemainingFailedEpisodeBeforeGroupingAndPaging()
    {
        await using var db = await TestDatabase.Create();
        var source = Guid.NewGuid();
        var removed = await db.AddFile("season/episode-12");
        var remaining = await db.AddFile("season/episode-13");
        removed.NzbBlobId = remaining.NzbBlobId = source;
        await db.AddResult(removed, HealthResult.Unhealthy, seconds: 10);
        var failure = await db.AddResult(remaining, HealthResult.Unhealthy);
        db.Items.Remove(removed);
        await db.SaveChangesAsync();

        var issues = HealthCheckQueries.IssueResults(db.Results);
        Assert.Equal(1, await issues.CountAsync());
        var row = await issues.OrderByDescending(x => x.CreatedAt).Take(1).SingleAsync();
        Assert.Equal(failure.Id, row.Id);
        var page = await GetHealthCheckHistoryController.EnrichIssueGroups(
            [new(row.Id, row.CreatedAt, row.DavItemId, row.Path, row.Result, row.RepairStatus,
                row.Message, row.Details, source, null)], db.Items, db.Results);
        Assert.Equal([remaining.Id], page.Single().IssueGroup!.FileIds);
        Assert.Single(page.Single().IssueGroup!.Files);
    }

    [Fact]
    public async Task HistoryCopiesAndDirectoriesAreNotActionableIssues()
    {
        await using var db = await TestDatabase.Create();
        var history = await db.AddFile("history-copy");
        history.HistoryItemId = Guid.NewGuid();
        var directory = await db.AddFile("directory", DavItem.ItemType.Directory);
        await db.AddResult(history, HealthResult.Unhealthy);
        await db.AddResult(directory, HealthResult.Unverified);

        Assert.Empty(await HealthCheckQueries.IssueResults(db.Results).ToListAsync());
        Assert.Equal(2, await db.Results.CountAsync());
    }

    [Fact]
    public async Task StreamedFilesInHistoryAreCheckedAndActionableButNotRepairableByArr()
    {
        // AIOStreams never removes its jobs from history, yet keeps serving their files.
        await using var db = await TestDatabase.Create();
        var history = db.Set<HistoryItem>();
        var streamedJob = new HistoryItem { Id = Guid.NewGuid(), FileName = "show.nzb", JobName = "show",
            Category = "TV", SubmissionSource = SabRequestSource.StreamingSubmissionSource };
        var arrJob = new HistoryItem { Id = Guid.NewGuid(), FileName = "movie.nzb", JobName = "movie",
            Category = "movies", SubmissionSource = SabRequestSource.RadarrSubmissionSource };
        history.AddRange(streamedJob, arrJob);
        var streamed = await db.AddFile("TV/show/episode.mkv");
        var arrCopy = await db.AddFile("movies/movie/movie.mkv");
        var released = await db.AddFile("tv/released/episode.mkv");
        streamed.HistoryItemId = streamedJob.Id;
        streamed.NzbBlobId = Guid.NewGuid();
        arrCopy.HistoryItemId = arrJob.Id;
        await db.SaveChangesAsync();
        var result = await db.AddResult(streamed, HealthResult.Unhealthy);
        await db.AddResult(arrCopy, HealthResult.Unhealthy);

        var checkable = await HealthCheckQueries.CheckableFiles(db.Items, history).Select(x => x.Id).ToListAsync();
        Assert.Contains(streamed.Id, checkable);
        Assert.Contains(released.Id, checkable);
        Assert.DoesNotContain(arrCopy.Id, checkable);
        var issue = Assert.Single(await HealthCheckQueries.IssueResults(db.Results).ToListAsync());
        Assert.Equal(result.Id, issue.Id);

        var page = new List<HealthCheckHistoryItem> { new(issue.Id, issue.CreatedAt, issue.DavItemId,
            issue.Path, issue.Result, issue.RepairStatus, issue.Message, issue.Details, null, null) };
        var group = Assert.Single(await GetHealthCheckHistoryController.EnrichIssueGroups(
            page, db.Items, db.Results, recoveries: db.Recoveries, history: history)).IssueGroup!;
        Assert.Equal(streamedJob.Id, group.StreamedJobId);
        Assert.Equal([streamed.Id], group.FileIds);
        Assert.Null(group.NewRecoveryResultId);
    }

    [Fact]
    public async Task SavedEpisodeRecoveryRemainsActionableAfterCleanupUntilConfirmed()
    {
        await using var db = await TestDatabase.Create();
        var source = Guid.NewGuid();
        var episode = await db.AddFile("season/episode-12");
        var sibling = await db.AddFile("season/episode-13");
        episode.NzbBlobId = sibling.NzbBlobId = source;
        var result = await db.AddResult(episode, HealthResult.Unhealthy);
        await db.AddResult(sibling, HealthResult.Unhealthy, seconds: 10);
        var recovery = new HealthRecovery { DavItemId = episode.Id, ResultId = result.Id,
            SourceNzbId = source, Scope = "Episode", State = "NoMatch", TargetJson = "{}" };
        db.Recoveries.Add(recovery);
        db.Items.Remove(episode);
        await db.SaveChangesAsync();

        Assert.Equal(result.Id, (await HealthCheckQueries.IssueResults(db.Results).SingleAsync()).Id);
        recovery.State = "Replaced";
        result.RepairStatus = RepairAction.Replaced;
        await db.SaveChangesAsync();
        Assert.Equal(sibling.Id, (await HealthCheckQueries.IssueResults(db.Results).SingleAsync()).DavItemId);
        Assert.Equal(result.Id, (await HealthCheckQueries.RepairedResults(db.Results, db.Recoveries).SingleAsync()).Id);
    }

    [Fact]
    public async Task EpisodeReplacementExcludesRetainedOriginalFromSiblingDamageAndRecheck()
    {
        await using var db = await TestDatabase.Create();
        var source = Guid.NewGuid();
        var repaired = await db.AddFile("season/episode-12");
        var remaining = await db.AddFile("season/episode-13");
        repaired.NzbBlobId = remaining.NzbBlobId = source;
        var original = await db.AddResult(repaired, HealthResult.Unhealthy, article: "repaired-article");
        original.RepairStatus = RepairAction.Replaced;
        // An unverified attempt can retain evidence without receiving the Replaced marker.
        await db.AddResult(repaired, HealthResult.Unverified, article: "retired-evidence");
        var failure = await db.AddResult(remaining, HealthResult.Unhealthy, article: "remaining-article");
        db.Recoveries.Add(new HealthRecovery { DavItemId = repaired.Id, ResultId = original.Id,
            SourceNzbId = source, Scope = "Episode", State = "Replaced" });
        await db.SaveChangesAsync();

        var page = await GetHealthCheckHistoryController.EnrichIssueGroups(
            [new(failure.Id, failure.CreatedAt, failure.DavItemId, failure.Path, failure.Result,
                failure.RepairStatus, failure.Message, failure.Details, source, null)],
            db.Items, db.Results, recoveries: db.Recoveries);
        var group = Assert.Single(page).IssueGroup!;
        Assert.Equal([remaining.Id], group.FileIds);
        Assert.Equal(remaining.Id, Assert.Single(group.Files).DavItemId);
        Assert.Equal(["remaining-article"], group.Files[0].MissingArticleIds);
        Assert.Equal(1, group.ConfirmedMissingArticles);
        Assert.Equal(1, group.RecordedFailedChecks);
        Assert.Equal(failure.Id, (await HealthCheckQueries.IssueResults(db.Results).SingleAsync()).Id);
        await db.AddResult(remaining, HealthResult.Healthy, seconds: 10);
        Assert.Empty(await HealthCheckQueries.IssueResults(db.Results).ToListAsync());
    }

    [Theory]
    [InlineData("Monitoring")]
    [InlineData("NoMatch")]
    public async Task CleanedRecoveryAnchorStillIncludesLivingSeasonFilesForRecheck(string state)
    {
        await using var db = await TestDatabase.Create();
        var source = Guid.NewGuid();
        var removed = await db.AddFile("season/episode-12");
        var remaining = await db.AddFile("season/episode-13");
        removed.NzbBlobId = remaining.NzbBlobId = source;
        var failure = await db.AddResult(removed, HealthResult.Unhealthy, article: "pending-article");
        await db.AddResult(remaining, HealthResult.Unhealthy, article: "remaining-article");
        db.Recoveries.Add(new HealthRecovery { DavItemId = removed.Id, ResultId = failure.Id,
            SourceNzbId = source, Scope = "Episode", State = state, TargetJson = "{}" });
        db.Items.Remove(removed);
        await db.SaveChangesAsync();

        var anchor = await HealthCheckQueries.IssueResults(db.Results).SingleAsync();
        Assert.Equal(failure.Id, anchor.Id);
        var page = await GetHealthCheckHistoryController.EnrichIssueGroups(
            [new(anchor.Id, anchor.CreatedAt, anchor.DavItemId, anchor.Path, anchor.Result,
                anchor.RepairStatus, anchor.Message, anchor.Details, null, null)],
            db.Items, db.Results, recoveries: db.Recoveries);
        var group = Assert.Single(page).IssueGroup!;
        Assert.Equal([remaining.Id], group.FileIds);
        Assert.Equal(2, group.Files.Count);
        Assert.Equal(2, group.ConfirmedMissingArticles);
    }

    [Fact]
    public async Task CleanedEpisodeRepairsKeepSharedSourceIdentityAndAllPendingDetails()
    {
        await using var db = await TestDatabase.Create();
        var source = Guid.NewGuid();
        var first = await db.AddFile("season/episode-12");
        var second = await db.AddFile("season/episode-13");
        var healthy = await db.AddFile("season/episode-14");
        first.NzbBlobId = second.NzbBlobId = healthy.NzbBlobId = source;
        var firstResult = await db.AddResult(first, HealthResult.Unhealthy, article: "first-pending-article");
        var secondResult = await db.AddResult(second, HealthResult.Unhealthy, article: "second-pending-article", seconds: 1);
        await db.AddResult(healthy, HealthResult.Healthy);
        db.Recoveries.AddRange(
            new HealthRecovery { DavItemId = first.Id, ResultId = firstResult.Id,
                SourceNzbId = source, Scope = "Episode", State = "Monitoring", TargetJson = "{}" },
            new HealthRecovery { DavItemId = second.Id, ResultId = secondResult.Id,
                SourceNzbId = source, Scope = "Episode", State = "NoMatch", TargetJson = "{}" });
        db.Items.RemoveRange(first, second);
        await db.SaveChangesAsync();

        var anchor = await HealthCheckQueries.IssueResults(db.Results).SingleAsync();
        var page = await GetHealthCheckHistoryController.EnrichIssueGroups(
            [new(anchor.Id, anchor.CreatedAt, anchor.DavItemId, anchor.Path, anchor.Result,
                anchor.RepairStatus, anchor.Message, anchor.Details, null, null)],
            db.Items, db.Results, recoveries: db.Recoveries);

        var item = Assert.Single(page);
        Assert.Equal(source, item.NzbBlobId); // Lets the UI associate both independent recovery rows.
        Assert.Null(item.NzbName); // Source identity does not invent retained NZB metadata.
        var group = item.IssueGroup!;
        Assert.Equal([healthy.Id], group.FileIds);
        Assert.Equal(2, group.ConfirmedMissingArticles);
        Assert.Equal(2, group.RecordedFailedChecks);
        Assert.Contains(group.Files, x => x.DavItemId == first.Id);
        Assert.Contains(group.Files, x => x.DavItemId == second.Id);
    }

    [Theory]
    [InlineData(HealthResult.Healthy)]
    [InlineData(HealthResult.Unverified)]
    public async Task NewRecoveryChoiceUsesLatestVerdictWhenChecksShareATimestamp(HealthResult latestVerdict)
    {
        await using var db = await TestDatabase.Create();
        var source = Guid.NewGuid();
        var anchorFile = await db.AddFile("season/episode-12.mkv");
        var candidate = await db.AddFile("season/episode-13.mkv");
        anchorFile.NzbBlobId = candidate.NzbBlobId = source;
        var anchor = await db.AddResult(anchorFile, HealthResult.Unhealthy);
        db.Recoveries.Add(new HealthRecovery { DavItemId = anchorFile.Id, ResultId = anchor.Id,
            SourceNzbId = source, Scope = "Episode", State = "Attention", TargetJson = "{}" });
        await db.AddResult(candidate, HealthResult.Unhealthy, "ffffffff-ffff-ffff-ffff-ffffffffffff");
        await db.AddResult(candidate, latestVerdict, "00000000-0000-0000-0000-000000000001");

        Assert.Null((await EnrichIssue(db, anchor)).IssueGroup!.NewRecoveryResultId);

        var current = await db.AddResult(candidate, HealthResult.Unhealthy, "00000000-0000-0000-0000-000000000002");
        var item = await EnrichIssue(db, anchor);
        Assert.Equal(anchor.Id, item.Id);
        Assert.Equal(current.Id, item.IssueGroup!.NewRecoveryResultId);
    }

    [Fact]
    public async Task NewRecoveryChoiceExcludesUnavailableFilesAndEveryExistingEpisodeAttempt()
    {
        await using var db = await TestDatabase.Create();
        var source = Guid.NewGuid();
        var anchorFile = await db.AddFile("season/anchor.mkv");
        anchorFile.NzbBlobId = source;
        var anchor = await db.AddResult(anchorFile, HealthResult.Unhealthy);
        db.Recoveries.Add(new HealthRecovery { DavItemId = anchorFile.Id, ResultId = anchor.Id,
            SourceNzbId = source, Scope = "Episode", State = "Monitoring", TargetJson = "{}" });

        foreach (var state in new[] { "Queued", "Monitoring", "Attention", "NoMatch", "Failed", "Replaced" })
        {
            var (file, failure) = await AddCandidate($"{state}.mkv");
            db.Recoveries.Add(new HealthRecovery { DavItemId = file.Id, ResultId = failure.Id,
                SourceNzbId = source, Scope = "Episode", State = state });
        }
        var (healthy, _) = await AddCandidate("healthy.mkv");
        await db.AddResult(healthy, HealthResult.Healthy);
        var (unverified, _) = await AddCandidate("unverified.mkv");
        await db.AddResult(unverified, HealthResult.Unverified);
        var (deleted, _) = await AddCandidate("deleted.mkv");
        db.Items.Remove(deleted);
        var (_, retired) = await AddCandidate("retired.mkv");
        retired.RepairStatus = RepairAction.Replaced;
        var (history, _) = await AddCandidate("history.mkv");
        history.HistoryItemId = Guid.NewGuid();
        await AddCandidate("directory.mkv", DavItem.ItemType.Directory);
        await AddCandidate("subtitle.srt");
        var (unrelated, _) = await AddCandidate("unrelated.mkv");
        unrelated.NzbBlobId = Guid.NewGuid();
        var (unknownSource, _) = await AddCandidate("unknown-source.mkv");
        unknownSource.NzbBlobId = null;
        await db.SaveChangesAsync();

        Assert.Null((await EnrichIssue(db, anchor)).IssueGroup!.NewRecoveryResultId);

        var (_, eligible) = await AddCandidate("new-failure.mkv");
        Assert.Equal(eligible.Id, (await EnrichIssue(db, anchor)).IssueGroup!.NewRecoveryResultId);

        async Task<(DavItem File, HealthCheckResult Result)> AddCandidate(string name,
            DavItem.ItemType type = DavItem.ItemType.UsenetFile)
        {
            var file = await db.AddFile("season/" + name, type);
            file.NzbBlobId = source;
            return (file, await db.AddResult(file, HealthResult.Unhealthy));
        }
    }

    [Theory]
    [InlineData("Resolving", "Queued")]
    [InlineData("SeasonPack", "Monitoring")]
    [InlineData("SeasonPack", "Attention")]
    [InlineData("SeasonPack", "NoMatch")]
    [InlineData("SeasonPack", "Replaced")]
    public async Task OverlappingSourceRecoveryPreventsANewEpisodeChoice(string scope, string state)
    {
        await using var db = await TestDatabase.Create();
        var source = Guid.NewGuid();
        var original = await db.AddFile("season/episode-12.mkv");
        var sibling = await db.AddFile("season/episode-13.mkv");
        original.NzbBlobId = sibling.NzbBlobId = source;
        var anchor = await db.AddResult(original, HealthResult.Unhealthy);
        await db.AddResult(sibling, HealthResult.Unhealthy);
        db.Recoveries.Add(new HealthRecovery { DavItemId = original.Id, ResultId = anchor.Id,
            SourceNzbId = source, Scope = scope, State = state, TargetJson = "{}" });
        db.Items.Remove(original);
        await db.SaveChangesAsync();

        var item = await EnrichIssue(db, anchor);

        Assert.Equal(anchor.Id, item.Id);
        Assert.Equal(source, item.NzbBlobId);
        Assert.Null(item.IssueGroup!.NewRecoveryResultId);
    }

    [Theory]
    [InlineData(HealthResult.Healthy)]
    [InlineData(HealthResult.Unverified)]
    [InlineData(HealthResult.Unhealthy)]
    public async Task PendingReplacementKeepsActionIdAndShowsLatestSameFileCheck(HealthResult verdict)
    {
        await using var db = await TestDatabase.Create();
        var file = await db.AddFile("season/episode-12.mkv");
        var sibling = await db.AddFile("season/episode-13.mkv");
        file.NzbBlobId = sibling.NzbBlobId = Guid.NewGuid();
        var original = await db.AddResult(file, HealthResult.Unhealthy, article: "old");
        db.Recoveries.Add(new HealthRecovery { DavItemId = file.Id, ResultId = original.Id,
            SourceNzbId = file.NzbBlobId, Scope = "Episode", State = "Attention", TargetJson = "{}" });
        // Same timestamp, so insertion order must break the tie.
        var latest = new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = file.Id, Path = file.Path,
            CreatedAt = original.CreatedAt, Result = verdict, Message = "Latest",
            Details = new HealthCheckDetails { Manual = true, TotalSegments = 8641,
                MissingArticleIds = verdict == HealthResult.Unhealthy ? ["new"] : [] } };
        db.Results.Add(latest);
        await db.SaveChangesAsync();
        await db.AddResult(sibling, HealthResult.Unhealthy, seconds: 10, article: "sibling");

        var row = await HealthCheckQueries.IssueResults(db.Results).SingleAsync();
        var item = await EnrichIssue(db, row);
        Assert.Equal(original.Id, item.Id);
        Assert.Equal("old", item.Details!.MissingArticleId);
        Assert.Equal(latest.Id, item.LatestCheck!.Id);
        Assert.Equal(verdict, item.LatestCheck.Result);
        Assert.Equal("Latest", item.LatestCheck.Message);
        Assert.True(item.LatestCheck.Details!.Manual);
        Assert.Equal(latest.Details!.MissingArticleIds, item.LatestCheck.Details.MissingArticleIds);

        var summary = Assert.Single(await GetHealthCheckHistoryController.EnrichIssueGroups(
            [item], db.Items, db.Results, recoveries: db.Recoveries, includeEvidence: false));
        Assert.Equal(latest.Id, summary.LatestCheck!.Id);
        Assert.Null(summary.LatestCheck.Details);
        Assert.Null(summary.LatestCheck.Message);
    }

    private static async Task<HealthCheckHistoryItem> EnrichIssue(TestDatabase db, HealthCheckResult anchor) =>
        Assert.Single(await GetHealthCheckHistoryController.EnrichIssueGroups(
            [new(anchor.Id, anchor.CreatedAt, anchor.DavItemId, anchor.Path, anchor.Result,
                anchor.RepairStatus, anchor.Message, anchor.Details, null, null)],
            db.Items, db.Results, recoveries: db.Recoveries));

    [Fact]
    public async Task SeparateEpisodeRepairsRemainSeparateInRepairedListAfterCleanup()
    {
        await using var db = await TestDatabase.Create();
        var source = Guid.NewGuid();
        for (var episode = 1; episode <= 2; episode++)
        {
            var file = await db.AddFile($"season/episode-{episode}");
            file.NzbBlobId = source;
            var result = await db.AddResult(file, HealthResult.Unhealthy);
            result.RepairStatus = RepairAction.Replaced;
            db.Recoveries.Add(new HealthRecovery { DavItemId = file.Id, ResultId = result.Id,
                SourceNzbId = source, Scope = "Episode", State = "Replaced" });
        }
        await db.SaveChangesAsync();
        db.Items.RemoveRange(await db.Items.ToListAsync());
        await db.SaveChangesAsync();
        Assert.Equal(2, await HealthCheckQueries.RepairedResults(db.Results, db.Recoveries).CountAsync());
        Assert.Empty(await HealthCheckQueries.IssueResults(db.Results).ToListAsync());
    }

    [Fact]
    public void RepairedListRequestSupportsIndependentPagination()
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?repairedOnly=true&offset=50&pageSize=50");
        var request = new GetHealthCheckHistoryRequest(context);
        Assert.True(request.RepairedOnly);
        Assert.Equal(50, request.Offset);
        Assert.Equal(50, request.PageSize);
        Assert.False(request.IncludeSuccessful);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("invalid")]
    public void HistoryRejectsInvalidOffsets(string offset)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?offset=" + offset);
        Assert.Throws<BadHttpRequestException>(() => new GetHealthCheckHistoryRequest(context));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("?includeSuccessful=false", false)]
    [InlineData("?includeSuccessful=true", true)]
    public void RequestsHideSuccessfulChecksByDefault(string query, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString(query);
        Assert.Equal(expected, new GetHealthCheckHistoryRequest(context).IncludeSuccessful);
        Assert.Equal(expected, new GetHealthCheckQueueRequest(context).IncludeSuccessful);
    }

    private sealed class TestDatabase(SqliteConnection connection) : DbContext(
        new DbContextOptionsBuilder<TestDatabase>().UseSqlite(connection).Options)
    {
        public DbSet<DavItem> Items => Set<DavItem>();
        public DbSet<HealthCheckResult> Results => Set<HealthCheckResult>();
        public DbSet<HealthRecovery> Recoveries => Set<HealthRecovery>();

        public static async Task<TestDatabase> Create()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new TestDatabase(connection);
            await db.Database.EnsureCreatedAsync();
            return db;
        }

        public async Task<DavItem> AddFile(string name, DavItem.ItemType type = DavItem.ItemType.UsenetFile)
        {
            var item = new DavItem { Id = Guid.NewGuid(), IdPrefix = "test", Name = name, Path = $"/content/{name}", Type = type };
            Items.Add(item);
            await SaveChangesAsync();
            return item;
        }

        public async Task<HealthCheckResult> AddResult(DavItem item, HealthResult result, string? id = null, int seconds = 0, string? article = null)
        {
            var entry = new HealthCheckResult
            {
                Id = id is null ? Guid.NewGuid() : Guid.Parse(id), DavItemId = item.Id, Path = item.Path,
                CreatedAt = DateTimeOffset.Parse("2026-09-05T12:00:00Z").AddSeconds(seconds), Result = result,
                Details = article is null ? null : new HealthCheckDetails { MissingArticleId = article },
            };
            Results.Add(entry);
            await SaveChangesAsync();
            return entry;
        }

        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<DavItem>().ToTable("DavItems");
            builder.Entity<HistoryItem>().ToTable("HistoryItems");
            HealthRecovery.Configure(builder);
            builder.Entity<HealthCheckResult>().ToTable("HealthCheckResults");
            builder.Entity<HealthCheckResult>().Property(x => x.CreatedAt)
                .HasConversion(x => x.ToUnixTimeSeconds(), x => DateTimeOffset.FromUnixTimeSeconds(x));
            builder.Entity<HealthCheckResult>().HasIndex(x => new { x.DavItemId, x.CreatedAt });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
