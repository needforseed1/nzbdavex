using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Tasks;

internal static class UnlinkedFileCleanup
{
    internal sealed record Item(Guid Id, int Type, string Path);
    internal sealed record SnapshotItem(Guid Id, int Type, int SubType, string Path, DateTime CreatedAt);
    internal sealed record SnapshotClaim(bool Claimed, bool Exists, UnlinkedCleanupRunStatus? Status,
        bool NeedsConfirmation = false);
    internal sealed record SnapshotReport(
        Guid RunId,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ConsumedAt,
        DateTimeOffset? CompletedAt,
        UnlinkedCleanupRunStatus Status,
        int RawLinkCount,
        int UniqueLinkedFileCount,
        int CandidateCount,
        int MountedFileCount,
        int DeletedCount,
        int SkippedCount,
        string? Message,
        IReadOnlyList<SnapshotCandidateReport> Candidates);
    internal sealed record SnapshotCandidateReport(
        Guid DavItemId,
        string Path,
        int CapturedType,
        int CapturedSubType,
        DateTime CapturedCreatedAt,
        UnlinkedCleanupCandidateOutcome Outcome,
        string? Reason,
        DateTimeOffset? ProcessedAt);

    public static async Task StageLinkedIdsAsync(DbContext db, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync(
            """
            DROP TABLE IF EXISTS TMP_LINKED_FILES;
            DROP TABLE IF EXISTS TMP_LINKED_FILES_UNIQUE;
            CREATE TABLE TMP_LINKED_FILES (Id TEXT NOT NULL PRIMARY KEY);
            """, ct).ConfigureAwait(false);

        // The scanner already deduplicates IDs. Build the index while inserting
        // and commit once, avoiding a second table copy and a commit per batch.
        foreach (var batch in ids.Chunk(100))
        {
            var values = string.Join(",", batch.Select((_, i) => $"({{{i}}})"));
            var command = FormattableStringFactory.Create($"INSERT INTO TMP_LINKED_FILES (Id) VALUES {values}",
                batch.Cast<object>().ToArray());
            await db.Database.ExecuteSqlInterpolatedAsync(command, ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public static Task<int> CountAsync(DbContext db, DateTime createdBefore, CancellationToken ct) =>
        db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS Value FROM DavItems i
            WHERE i.Type = {(int)DavItem.ItemType.UsenetFile}
              AND i.HistoryItemId IS NULL AND i.CreatedAt < {createdBefore}
              AND NOT EXISTS (SELECT 1 FROM TMP_LINKED_FILES t WHERE t.Id = i.Id)
            """).SingleAsync(ct);

    public static Task<int> CountMountedAsync(DbContext db, DateTime createdBefore, CancellationToken ct) =>
        db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS Value FROM DavItems i
            WHERE i.Type = {(int)DavItem.ItemType.UsenetFile}
              AND i.HistoryItemId IS NULL AND i.CreatedAt < {createdBefore}
            """).SingleAsync(ct);

    /// <summary>
    /// Most eligible files lacking a link usually means the scan missed the library (container binds,
    /// library setting, or a media server reading the mount directly), not that they are orphans.
    /// </summary>
    public static bool IsMostlyUnlinked(int candidateCount, int mountedFileCount) =>
        mountedFileCount > 0 && candidateCount * 2 > mountedFileCount;

    public static Task<List<Item>> FindAsync(DbContext db, DateTime createdBefore, CancellationToken ct) =>
        db.Database.SqlQuery<Item>($"""
            SELECT Id, Type, Path FROM DavItems i
            WHERE i.Type = {(int)DavItem.ItemType.UsenetFile}
              AND i.HistoryItemId IS NULL AND i.CreatedAt < {createdBefore}
              AND NOT EXISTS (SELECT 1 FROM TMP_LINKED_FILES t WHERE t.Id = i.Id)
            """).ToListAsync(ct);

    public static Task<List<SnapshotItem>> FindSnapshotItemsAsync(
        DbContext db, DateTime createdBefore, CancellationToken ct) =>
        db.Database.SqlQuery<SnapshotItem>($"""
            SELECT Id, Type, SubType, Path, CreatedAt FROM DavItems i
            WHERE i.Type = {(int)DavItem.ItemType.UsenetFile}
              AND i.HistoryItemId IS NULL AND i.CreatedAt < {createdBefore}
              AND NOT EXISTS (SELECT 1 FROM TMP_LINKED_FILES t WHERE t.Id = i.Id)
            """).ToListAsync(ct);

    public static async Task<SnapshotReport> CreateSnapshotAsync(
        DbContext db,
        Guid runId,
        DateTimeOffset createdAt,
        DateTime createdBefore,
        int rawLinkCount,
        int uniqueLinkedFileCount,
        CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var items = await FindSnapshotItemsAsync(db, createdBefore, ct).ConfigureAwait(false);
        var mountedFileCount = await CountMountedAsync(db, createdBefore, ct).ConfigureAwait(false);
        var run = new UnlinkedCleanupRun
        {
            Id = runId,
            CreatedAt = createdAt,
            Status = UnlinkedCleanupRunStatus.Ready,
            RawLinkCount = rawLinkCount,
            UniqueLinkedFileCount = uniqueLinkedFileCount,
            CandidateCount = items.Count,
            MountedFileCount = mountedFileCount,
        };
        db.Set<UnlinkedCleanupRun>().Add(run);
        db.Set<UnlinkedCleanupCandidate>().AddRange(items.Select(item => new UnlinkedCleanupCandidate
        {
            RunId = runId,
            DavItemId = item.Id,
            Path = item.Path,
            CapturedType = item.Type,
            CapturedSubType = item.SubType,
            CapturedCreatedAt = item.CreatedAt,
            Outcome = UnlinkedCleanupCandidateOutcome.Pending,
        }));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return (await GetSnapshotReportAsync(db, runId, ct).ConfigureAwait(false))!;
    }

    public static async Task<SnapshotReport?> GetSnapshotReportAsync(DbContext db, Guid runId, CancellationToken ct)
    {
        var run = await db.Set<UnlinkedCleanupRun>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == runId, ct).ConfigureAwait(false);
        if (run is null) return null;

        var candidates = await db.Set<UnlinkedCleanupCandidate>().AsNoTracking()
            .Where(x => x.RunId == runId)
            .OrderBy(x => x.Path)
            .ThenBy(x => x.DavItemId)
            .Select(x => new SnapshotCandidateReport(
                x.DavItemId,
                x.Path,
                x.CapturedType,
                x.CapturedSubType,
                x.CapturedCreatedAt,
                x.Outcome,
                x.Reason,
                x.ProcessedAt))
            .ToListAsync(ct).ConfigureAwait(false);

        return new SnapshotReport(
            run.Id,
            run.CreatedAt,
            run.ConsumedAt,
            run.CompletedAt,
            run.Status,
            run.RawLinkCount,
            run.UniqueLinkedFileCount,
            run.CandidateCount,
            run.MountedFileCount,
            run.DeletedCount,
            run.SkippedCount,
            run.Message,
            candidates);
    }

    public static async Task<SnapshotClaim> ClaimSnapshotAsync(
        DbContext db, Guid runId, DateTimeOffset consumedAt, bool confirmedMostlyUnlinked, CancellationToken ct)
    {
        // Mirrors IsMostlyUnlinked inside the claim, so an unconfirmed request can never start deleting.
        var claimed = await db.Set<UnlinkedCleanupRun>()
            .Where(x => x.Id == runId && x.Status == UnlinkedCleanupRunStatus.Ready
                && (confirmedMostlyUnlinked || x.MountedFileCount == 0 || x.CandidateCount * 2 <= x.MountedFileCount))
            .ExecuteUpdateAsync(update => update
                .SetProperty(x => x.Status, UnlinkedCleanupRunStatus.Processing)
                .SetProperty(x => x.ConsumedAt, consumedAt), ct)
            .ConfigureAwait(false);
        if (claimed == 1) return new SnapshotClaim(true, true, UnlinkedCleanupRunStatus.Processing);

        var run = await db.Set<UnlinkedCleanupRun>().AsNoTracking()
            .Where(x => x.Id == runId)
            .Select(x => new { x.Status, x.CandidateCount, x.MountedFileCount })
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return new SnapshotClaim(false, run is not null, run?.Status,
            run?.Status == UnlinkedCleanupRunStatus.Ready && IsMostlyUnlinked(run.CandidateCount, run.MountedFileCount));
    }

    public static async Task<IReadOnlyList<Item>> DeleteSnapshotCandidatesAsync(
        DbContext db,
        Guid runId,
        IReadOnlySet<Guid> linkedIds,
        DateTimeOffset processedAt,
        CancellationToken ct)
    {
        var deletedItems = new List<Item>();
        while (true)
        {
            var deleted = await db.Database.SqlQuery<Item>($"""
                DELETE FROM DavItems WHERE Id IN (
                    SELECT i.Id
                    FROM UnlinkedCleanupCandidates c
                    JOIN DavItems i ON i.Id = c.DavItemId
                    WHERE c.RunId = {runId} AND c.Outcome = {UnlinkedCleanupCandidateOutcome.Pending.ToString()}
                      AND i.Type = {(int)DavItem.ItemType.UsenetFile}
                      AND i.HistoryItemId IS NULL
                      AND NOT EXISTS (SELECT 1 FROM TMP_LINKED_FILES t WHERE t.Id = i.Id)
                    LIMIT 100
                ) RETURNING Id, Type, Path
                """).ToListAsync(ct).ConfigureAwait(false);
            if (deleted.Count == 0) break;

            deletedItems.AddRange(deleted);
            foreach (var batch in deleted.Select(x => x.Id).Chunk(100))
            {
                await db.Set<UnlinkedCleanupCandidate>()
                    .Where(x => x.RunId == runId && batch.Contains(x.DavItemId))
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(x => x.Outcome, UnlinkedCleanupCandidateOutcome.Deleted)
                        .SetProperty(x => x.Reason, "Deleted after safety revalidation")
                        .SetProperty(x => x.ProcessedAt, processedAt), ct)
                    .ConfigureAwait(false);
            }
        }

        var pending = await db.Set<UnlinkedCleanupCandidate>().AsNoTracking()
            .Where(x => x.RunId == runId && x.Outcome == UnlinkedCleanupCandidateOutcome.Pending)
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var batch in pending.Chunk(100))
        {
            var ids = batch.Select(x => x.DavItemId).ToArray();
            var current = await db.Set<DavItem>().AsNoTracking()
                .Where(x => ids.Contains(x.Id))
                .Select(x => new { x.Id, x.Type, x.HistoryItemId })
                .ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);

            foreach (var candidate in batch)
            {
                var reason = !current.TryGetValue(candidate.DavItemId, out var item)
                    ? "DavItem no longer exists"
                    : linkedIds.Contains(candidate.DavItemId)
                        ? "Linked in the library after the dry-run"
                        : item.Type != DavItem.ItemType.UsenetFile
                            ? "DavItem is no longer an eligible Usenet file"
                            : item.HistoryItemId is not null
                                ? "DavItem gained HistoryItemId after the dry-run"
                                : "DavItem state changed during deletion; skipped conservatively";

                await db.Set<UnlinkedCleanupCandidate>()
                    .Where(x => x.RunId == runId && x.DavItemId == candidate.DavItemId &&
                                x.Outcome == UnlinkedCleanupCandidateOutcome.Pending)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(x => x.Outcome, UnlinkedCleanupCandidateOutcome.Skipped)
                        .SetProperty(x => x.Reason, reason)
                        .SetProperty(x => x.ProcessedAt, processedAt), ct)
                    .ConfigureAwait(false);
            }
        }

        return deletedItems;
    }

    public static async Task CompleteSnapshotAsync(
        DbContext db,
        Guid runId,
        UnlinkedCleanupRunStatus status,
        DateTimeOffset completedAt,
        string? message,
        CancellationToken ct)
    {
        var deletedCount = await db.Set<UnlinkedCleanupCandidate>()
            .CountAsync(x => x.RunId == runId && x.Outcome == UnlinkedCleanupCandidateOutcome.Deleted, ct)
            .ConfigureAwait(false);
        var skippedCount = await db.Set<UnlinkedCleanupCandidate>()
            .CountAsync(x => x.RunId == runId && x.Outcome == UnlinkedCleanupCandidateOutcome.Skipped, ct)
            .ConfigureAwait(false);
        await db.Set<UnlinkedCleanupRun>()
            .Where(x => x.Id == runId && x.Status == UnlinkedCleanupRunStatus.Processing)
            .ExecuteUpdateAsync(update => update
                .SetProperty(x => x.Status, status)
                .SetProperty(x => x.CompletedAt, completedAt)
                .SetProperty(x => x.DeletedCount, deletedCount)
                .SetProperty(x => x.SkippedCount, skippedCount)
                .SetProperty(x => x.Message, message), ct)
            .ConfigureAwait(false);
    }

    public static Task<List<Item>> RemoveFilesAsync(DbContext db, DateTime createdBefore, CancellationToken ct) =>
        db.Database.SqlQuery<Item>($"""
            DELETE FROM DavItems WHERE Id IN (
                SELECT i.Id FROM DavItems i
                WHERE i.Type = {(int)DavItem.ItemType.UsenetFile}
                  AND i.HistoryItemId IS NULL AND i.CreatedAt < {createdBefore}
                  AND NOT EXISTS (SELECT 1 FROM TMP_LINKED_FILES t WHERE t.Id = i.Id)
                LIMIT 100
            ) RETURNING Id, Type, Path
            """).ToListAsync(ct);

    public static Task<List<Item>> RemoveEmptyDirectoriesAsync(DbContext db, DateTime createdBefore, CancellationToken ct) =>
        db.Database.SqlQuery<Item>($"""
            DELETE FROM DavItems WHERE Id IN (
                SELECT d.Id FROM DavItems d
                WHERE d.SubType = {(int)DavItem.ItemSubType.Directory}
                  AND d.CreatedAt < {createdBefore}
                  AND NOT EXISTS (SELECT 1 FROM DavItems c WHERE c.ParentId = d.Id)
                LIMIT 100
            ) RETURNING Id, Type, Path
            """).ToListAsync(ct);
}
