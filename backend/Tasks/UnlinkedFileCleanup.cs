using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Tasks;

internal static class UnlinkedFileCleanup
{
    internal sealed record Item(Guid Id, int Type, string Path);
    internal sealed record SnapshotItem(Guid Id, int Type, int SubType, string Path, DateTime CreatedAt);
    internal sealed record SnapshotClaim(bool Claimed, bool Exists, UnlinkedCleanupRunStatus? Status);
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
        IReadOnlyList<SnapshotCandidateReport> Candidates,
        ScanDetails? Details = null);

    internal sealed record FolderLinks(string Folder, int Links);
    internal sealed record UnrecognizedLinkSample(string LinkPath, string Target);

    /// <summary>
    /// What the library scan saw, kept with the report so a scan that missed part of the
    /// library shows it: a mounted folder with no links, or links into nzbdavex it could not match.
    /// </summary>
    internal sealed record ScanDetails(
        IReadOnlyList<FolderLinks> Folders,
        int UnrecognizedLinkCount,
        IReadOnlyList<UnrecognizedLinkSample> UnrecognizedLinks)
    {
        internal const int MaxUnrecognizedSamples = 10;

        public static ScanDetails From(LibraryLinkScanner.ScanResult scan)
        {
            var unrecognized = scan.Unrecognized ?? [];
            return new ScanDetails(
                (scan.Folders ?? []).Select(x => new FolderLinks(x.Folder, x.Links)).ToList(),
                unrecognized.Count,
                unrecognized.Take(MaxUnrecognizedSamples)
                    .Select(x => new UnrecognizedLinkSample(x.LinkPath, x.Target)).ToList());
        }
    }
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
        CancellationToken ct,
        ScanDetails? details = null)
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
            ScanDetailsJson = details is null ? null : JsonSerializer.Serialize(details),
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
        await PruneOldSnapshotsAsync(db, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return (await GetSnapshotReportAsync(db, runId, ct).ConfigureAwait(false))!;
    }

    /// <summary>
    /// A daily scheduled scan adds a report every day. Keep the newest few for
    /// review and audit; a report being processed is never removed.
    /// </summary>
    internal const int RetainedSnapshots = 20;

    private static async Task PruneOldSnapshotsAsync(DbContext db, CancellationToken ct)
    {
        var expired = await db.Set<UnlinkedCleanupRun>().AsNoTracking()
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Skip(RetainedSnapshots)
            .Where(x => x.Status != UnlinkedCleanupRunStatus.Processing)
            .Select(x => x.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        if (expired.Count == 0) return;

        await db.Set<UnlinkedCleanupCandidate>().Where(x => expired.Contains(x.RunId))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.Set<UnlinkedCleanupRun>().Where(x => expired.Contains(x.Id))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The most recent scan, manual or scheduled, so a report survives a page reload.</summary>
    public static async Task<SnapshotReport?> GetLatestSnapshotReportAsync(DbContext db, CancellationToken ct)
    {
        var runId = await db.Set<UnlinkedCleanupRun>().AsNoTracking()
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return runId is { } id ? await GetSnapshotReportAsync(db, id, ct).ConfigureAwait(false) : null;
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
            candidates,
            run.ScanDetailsJson is { } json ? JsonSerializer.Deserialize<ScanDetails>(json) : null);
    }

    public static async Task<SnapshotClaim> ClaimSnapshotAsync(
        DbContext db, Guid runId, DateTimeOffset consumedAt, CancellationToken ct)
    {
        var claimed = await db.Set<UnlinkedCleanupRun>()
            .Where(x => x.Id == runId && x.Status == UnlinkedCleanupRunStatus.Ready)
            .ExecuteUpdateAsync(update => update
                .SetProperty(x => x.Status, UnlinkedCleanupRunStatus.Processing)
                .SetProperty(x => x.ConsumedAt, consumedAt), ct)
            .ConfigureAwait(false);
        if (claimed == 1) return new SnapshotClaim(true, true, UnlinkedCleanupRunStatus.Processing);

        var status = await db.Set<UnlinkedCleanupRun>().AsNoTracking()
            .Where(x => x.Id == runId)
            .Select(x => (UnlinkedCleanupRunStatus?)x.Status)
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return new SnapshotClaim(false, status.HasValue, status);
    }

    public static async Task<IReadOnlyList<Item>> DeleteSnapshotCandidatesAsync(
        DbContext db,
        Guid runId,
        IReadOnlySet<Guid> linkedIds,
        DateTimeOffset processedAt,
        CancellationToken ct,
        IReadOnlySet<Guid>? activeReadIds = null)
    {
        await StageProtectedIdsAsync(db, (IReadOnlyCollection<Guid>?)activeReadIds ?? [], ct).ConfigureAwait(false);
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
                      AND NOT EXISTS (SELECT 1 FROM TMP_ACTIVE_READS r WHERE r.Id = i.Id)
                      AND NOT EXISTS (
                          SELECT 1 FROM HealthRecoveries hr
                          WHERE hr.State IN ('Queued', 'Deleting', 'Searching', 'Submitting', 'Monitoring', 'Attention')
                            AND (hr.DavItemId = i.Id
                                OR (hr.Scope != 'Episode' AND i.NzbBlobId IS NOT NULL AND hr.SourceNzbId = i.NzbBlobId))
                      )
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
                .Select(x => new { x.Id, x.Type, x.HistoryItemId, x.NzbBlobId })
                .ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
            var nzbIds = current.Values.Select(x => x.NzbBlobId).OfType<Guid>().Distinct().ToArray();
            var activeStates = new[] { "Queued", "Deleting", "Searching", "Submitting", "Monitoring", "Attention" };
            var activeRecoveries = await db.Set<HealthRecovery>().AsNoTracking()
                .Where(hr => activeStates.Contains(hr.State)
                    && (ids.Contains(hr.DavItemId)
                        || (hr.Scope != "Episode" && hr.SourceNzbId != null && nzbIds.Contains(hr.SourceNzbId.Value))))
                .Select(hr => new { hr.DavItemId, hr.SourceNzbId, hr.Scope })
                .ToListAsync(ct).ConfigureAwait(false);

            foreach (var candidate in batch)
            {
                var hasActiveRecovery = current.TryGetValue(candidate.DavItemId, out var item)
                    && activeRecoveries.Any(hr => hr.DavItemId == item.Id
                        || (hr.Scope != "Episode" && item.NzbBlobId is { } sourceId && hr.SourceNzbId == sourceId));
                var reason = item is null
                    ? "DavItem no longer exists"
                    : linkedIds.Contains(candidate.DavItemId)
                        ? "Linked in the library after the dry-run"
                        : activeReadIds?.Contains(candidate.DavItemId) == true
                            ? "File is being played or was read recently"
                            : hasActiveRecovery
                                ? "File has an active health recovery"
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

    private static async Task StageProtectedIdsAsync(DbContext db, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync(
            """
            DROP TABLE IF EXISTS TMP_ACTIVE_READS;
            CREATE TABLE TMP_ACTIVE_READS (Id TEXT NOT NULL PRIMARY KEY);
            """, ct).ConfigureAwait(false);
        foreach (var batch in ids.Chunk(100))
        {
            var values = string.Join(",", batch.Select((_, i) => $"({{{i}}})"));
            var command = FormattableStringFactory.Create($"INSERT OR IGNORE INTO TMP_ACTIVE_READS (Id) VALUES {values}",
                batch.Cast<object>().ToArray());
            await db.Database.ExecuteSqlInterpolatedAsync(command, ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public static async Task<int> FailInterruptedProcessingRunsAsync(
        DbContext db, DateTimeOffset completedAt, CancellationToken ct)
    {
        var stuckIds = await db.Set<UnlinkedCleanupRun>().AsNoTracking()
            .Where(x => x.Status == UnlinkedCleanupRunStatus.Processing)
            .Select(x => x.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var runId in stuckIds)
        {
            await CompleteSnapshotAsync(
                db,
                runId,
                UnlinkedCleanupRunStatus.Failed,
                completedAt,
                "Interrupted by application restart before completion.",
                ct).ConfigureAwait(false);
        }
        return stuckIds.Count;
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

    public static Task<List<Item>> RemoveEmptyDirectoriesAsync(DbContext db, DateTime createdBefore, CancellationToken ct) =>
        db.Database.SqlQuery<Item>($"""
            DELETE FROM DavItems WHERE Id IN (
                SELECT d.Id FROM DavItems d
                WHERE d.SubType = {(int)DavItem.ItemSubType.Directory}
                  AND d.HistoryItemId IS NULL
                  AND d.CreatedAt < {createdBefore}
                  AND NOT EXISTS (SELECT 1 FROM DavItems c WHERE c.ParentId = d.Id)
                LIMIT 100
            ) RETURNING Id, Type, Path
            """).ToListAsync(ct);
}
