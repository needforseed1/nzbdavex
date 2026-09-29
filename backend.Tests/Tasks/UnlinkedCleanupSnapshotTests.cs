using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Tasks;

namespace NzbWebDAV.Tests.Tasks;

public sealed class UnlinkedCleanupSnapshotTests
{
    private static readonly DateTime Cutoff = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Local);

    [Fact]
    public async Task DryRunCandidateIdsAreTheExactMaximumDeletionSet()
    {
        await using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.AddFileAsync("/content/candidate.mkv");
        var linked = await fixture.AddFileAsync("/content/linked.mkv");
        await fixture.AddFileAsync("/content/history.mkv", historyItemId: Guid.NewGuid());
        await fixture.AddFileAsync("/content/recent.mkv", createdAt: Cutoff.AddMinutes(1));
        await fixture.AddDirectoryAsync("/content/empty");

        var report = await fixture.CreateSnapshotAsync([linked]);

        var captured = Assert.Single(report.Candidates);
        Assert.Equal(candidate, captured.DavItemId);
        Assert.Equal("/content/candidate.mkv", captured.Path);
        Assert.Equal((int)DavItem.ItemType.UsenetFile, captured.CapturedType);
        Assert.Equal((int)DavItem.ItemSubType.NzbFile, captured.CapturedSubType);
        Assert.Equal(UnlinkedCleanupRunStatus.Ready, report.Status);
        Assert.Equal(1, report.CandidateCount);
        // History and post-cutoff files are not eligible, so they do not count as mounted either.
        Assert.Equal(2, report.MountedFileCount);
    }

    [Theory]
    [InlineData(1, 2, true)]
    [InlineData(1, 1, false)]
    [InlineData(2, 1, false)]
    public async Task MostlyUnlinkedSnapshotCannotBeClaimedWithoutConfirmation(int linkedCount, int candidateCount, bool mostlyUnlinked)
    {
        // A scan that misses the library (wrong binds, media server reading the mount) flags most files.
        await using var fixture = await Fixture.CreateAsync();
        var linked = new List<Guid>();
        for (var i = 0; i < linkedCount; i++) linked.Add(await fixture.AddFileAsync($"/content/linked-{i}.mkv"));
        for (var i = 0; i < candidateCount; i++) await fixture.AddFileAsync($"/content/candidate-{i}.mkv");
        var report = await fixture.CreateSnapshotAsync(linked);

        var unconfirmed = await UnlinkedFileCleanup.ClaimSnapshotAsync(
            fixture.Db, report.RunId, DateTimeOffset.UtcNow, false, CancellationToken.None);

        Assert.Equal(!mostlyUnlinked, unconfirmed.Claimed);
        Assert.Equal(mostlyUnlinked, unconfirmed.NeedsConfirmation);
        if (!mostlyUnlinked) return;
        Assert.Equal(UnlinkedCleanupRunStatus.Ready, unconfirmed.Status);
        var confirmed = await UnlinkedFileCleanup.ClaimSnapshotAsync(
            fixture.Db, report.RunId, DateTimeOffset.UtcNow, true, CancellationToken.None);
        Assert.True(confirmed.Claimed);
    }

    [Fact]
    public async Task CandidateLinkedAfterDryRunIsSkipped()
    {
        await using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.AddFileAsync("/content/newly-linked.mkv");
        var report = await fixture.CreateSnapshotAsync([]);

        var completed = await fixture.ProcessSnapshotAsync(report.RunId, [candidate]);

        Assert.True(await fixture.ExistsAsync(candidate));
        Assert.Equal(0, completed.DeletedCount);
        Assert.Equal(1, completed.SkippedCount);
        Assert.Contains("Linked in the library", Assert.Single(completed.Candidates).Reason);
    }

    [Fact]
    public async Task CandidateThatGainsHistoryItemIdIsSkipped()
    {
        await using var fixture = await Fixture.CreateAsync();
        var candidate = await fixture.AddFileAsync("/content/history-later.mkv");
        var report = await fixture.CreateSnapshotAsync([]);
        await fixture.Db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE DavItems SET HistoryItemId = {Guid.NewGuid()} WHERE Id = {candidate}");

        var completed = await fixture.ProcessSnapshotAsync(report.RunId, []);

        Assert.True(await fixture.ExistsAsync(candidate));
        Assert.Contains("HistoryItemId", Assert.Single(completed.Candidates).Reason);
    }

    [Fact]
    public async Task ProtectedAndNewlyEligibleItemsCannotEnterReviewedDeletionSet()
    {
        await using var fixture = await Fixture.CreateAsync();
        var reviewed = await fixture.AddFileAsync("/content/reviewed.mkv");
        var protectedHistory = Guid.NewGuid();
        var protectedAtDryRun = await fixture.AddFileAsync(
            "/content/protected-at-review.mkv", historyItemId: protectedHistory);
        var report = await fixture.CreateSnapshotAsync([]);

        await fixture.Db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE DavItems SET HistoryItemId = NULL WHERE Id = {protectedAtDryRun}");
        var createdAfterDryRun = await fixture.AddFileAsync(
            "/content/created-after-review.mkv", createdAt: Cutoff.AddDays(-2));

        var completed = await fixture.ProcessSnapshotAsync(report.RunId, []);

        Assert.False(await fixture.ExistsAsync(reviewed));
        Assert.True(await fixture.ExistsAsync(protectedAtDryRun));
        Assert.True(await fixture.ExistsAsync(createdAfterDryRun));
        Assert.Equal([reviewed], completed.Candidates.Select(x => x.DavItemId));
        Assert.Equal(1, completed.DeletedCount);
    }

    [Fact]
    public async Task DeleteTargetsExplicitRunInsteadOfMostRecentDryRun()
    {
        await using var fixture = await Fixture.CreateAsync();
        var firstCandidate = await fixture.AddFileAsync("/content/first.mkv");
        var first = await fixture.CreateSnapshotAsync([]);
        var secondCandidate = await fixture.AddFileAsync("/content/second.mkv");
        var second = await fixture.CreateSnapshotAsync([firstCandidate]);

        var completedFirst = await fixture.ProcessSnapshotAsync(first.RunId, []);
        var untouchedSecond = await UnlinkedFileCleanup.GetSnapshotReportAsync(
            fixture.Db, second.RunId, CancellationToken.None);

        Assert.False(await fixture.ExistsAsync(firstCandidate));
        Assert.True(await fixture.ExistsAsync(secondCandidate));
        Assert.Equal([firstCandidate], completedFirst.Candidates.Select(x => x.DavItemId));
        Assert.Equal(UnlinkedCleanupRunStatus.Ready, untouchedSecond!.Status);
        Assert.Equal([secondCandidate], untouchedSecond.Candidates.Select(x => x.DavItemId));
    }

    [Fact]
    public async Task ConsumedAndInvalidSnapshotsCannotBeClaimedAgain()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.AddFileAsync("/content/one-shot.mkv");
        var report = await fixture.CreateSnapshotAsync([]);
        await fixture.ProcessSnapshotAsync(report.RunId, []);

        var reused = await UnlinkedFileCleanup.ClaimSnapshotAsync(
            fixture.Db, report.RunId, DateTimeOffset.UtcNow, true, CancellationToken.None);
        var missing = await UnlinkedFileCleanup.ClaimSnapshotAsync(
            fixture.Db, Guid.NewGuid(), DateTimeOffset.UtcNow, true, CancellationToken.None);

        Assert.False(reused.Claimed);
        Assert.True(reused.Exists);
        Assert.Equal(UnlinkedCleanupRunStatus.Consumed, reused.Status);
        Assert.False(missing.Claimed);
        Assert.False(missing.Exists);
    }

    [Fact]
    public async Task MissingAndNoLongerEligibleCandidatesAreAuditedAsSkipped()
    {
        await using var fixture = await Fixture.CreateAsync();
        var missing = await fixture.AddFileAsync("/content/missing.mkv");
        var changedType = await fixture.AddFileAsync("/content/type-changed.mkv");
        var report = await fixture.CreateSnapshotAsync([]);
        await fixture.Db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM DavItems WHERE Id = {missing}");
        await fixture.Db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE DavItems SET Type = {(int)DavItem.ItemType.Directory} WHERE Id = {changedType}");

        var completed = await fixture.ProcessSnapshotAsync(report.RunId, []);

        Assert.Equal(2, completed.SkippedCount);
        Assert.Contains(completed.Candidates, x => x.DavItemId == missing && x.Reason!.Contains("no longer exists"));
        Assert.Contains(completed.Candidates, x => x.DavItemId == changedType && x.Reason!.Contains("no longer an eligible"));
    }

    private sealed class Fixture(SqliteConnection connection, DavDatabaseContext db) : IAsyncDisposable
    {
        public DavDatabaseContext Db { get; } = db;

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<DavDatabaseContext>()
                .UseSqlite(connection)
                .Options;
            var db = new DavDatabaseContext(options);
            await db.Database.EnsureCreatedAsync();
            return new Fixture(connection, db);
        }

        public async Task<Guid> AddFileAsync(
            string path, Guid? historyItemId = null, DateTime? createdAt = null)
        {
            var id = Guid.NewGuid();
            await Db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO DavItems (Id, IdPrefix, CreatedAt, Name, Type, SubType, Path, HistoryItemId)
                VALUES ({id}, {id.ToString()[..5]}, {createdAt ?? Cutoff.AddDays(-1)}, {Path.GetFileName(path)},
                        {(int)DavItem.ItemType.UsenetFile}, {(int)DavItem.ItemSubType.NzbFile}, {path}, {historyItemId})
                """);
            return id;
        }

        public async Task<Guid> AddDirectoryAsync(string path)
        {
            var id = Guid.NewGuid();
            await Db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO DavItems (Id, IdPrefix, CreatedAt, Name, Type, SubType, Path)
                VALUES ({id}, {id.ToString()[..5]}, {Cutoff.AddDays(-1)}, {Path.GetFileName(path)},
                        {(int)DavItem.ItemType.Directory}, {(int)DavItem.ItemSubType.Directory}, {path})
                """);
            return id;
        }

        public async Task<UnlinkedFileCleanup.SnapshotReport> CreateSnapshotAsync(IReadOnlyCollection<Guid> linked)
        {
            await UnlinkedFileCleanup.StageLinkedIdsAsync(Db, linked, CancellationToken.None);
            return await UnlinkedFileCleanup.CreateSnapshotAsync(
                Db,
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                Cutoff,
                linked.Count,
                Math.Max(5, linked.Count),
                CancellationToken.None);
        }

        public async Task<UnlinkedFileCleanup.SnapshotReport> ProcessSnapshotAsync(
            Guid runId, IReadOnlyCollection<Guid> linked)
        {
            var claim = await UnlinkedFileCleanup.ClaimSnapshotAsync(
                Db, runId, DateTimeOffset.UtcNow, true, CancellationToken.None);
            Assert.True(claim.Claimed);
            await UnlinkedFileCleanup.StageLinkedIdsAsync(Db, linked, CancellationToken.None);
            await UnlinkedFileCleanup.DeleteSnapshotCandidatesAsync(
                Db, runId, linked.ToHashSet(), DateTimeOffset.UtcNow, CancellationToken.None);
            await UnlinkedFileCleanup.CompleteSnapshotAsync(
                Db,
                runId,
                UnlinkedCleanupRunStatus.Consumed,
                DateTimeOffset.UtcNow,
                "Complete",
                CancellationToken.None);
            return (await UnlinkedFileCleanup.GetSnapshotReportAsync(Db, runId, CancellationToken.None))!;
        }

        public Task<bool> ExistsAsync(Guid id) =>
            Db.Items.AsNoTracking().AnyAsync(x => x.Id == id);

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
