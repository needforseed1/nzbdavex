using NzbWebDAV.Tasks;

namespace NzbWebDAV.Api.Controllers.RemoveUnlinkedFiles;

public sealed record UnlinkedCleanupRunResponse(
    Guid RunId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ConsumedAt,
    DateTimeOffset? CompletedAt,
    string State,
    int RawLinkCount,
    int UniqueLinkedFileCount,
    int CandidateCount,
    int MountedFileCount,
    int DeletedCount,
    int SkippedCount,
    string? Message,
    IReadOnlyList<UnlinkedCleanupCandidateResponse> Candidates,
    // Null for runs recorded before the scan kept these details.
    IReadOnlyList<UnlinkedCleanupFolderResponse>? LinkFolders,
    int? UnrecognizedLinkCount,
    IReadOnlyList<UnlinkedCleanupUnrecognizedLinkResponse>? UnrecognizedLinks)
{
    internal static UnlinkedCleanupRunResponse From(UnlinkedFileCleanup.SnapshotReport report) => new(
        report.RunId,
        report.CreatedAt,
        report.ConsumedAt,
        report.CompletedAt,
        report.Status.ToString(),
        report.RawLinkCount,
        report.UniqueLinkedFileCount,
        report.CandidateCount,
        report.MountedFileCount,
        report.DeletedCount,
        report.SkippedCount,
        report.Message,
        report.Candidates.Select(candidate => new UnlinkedCleanupCandidateResponse(
            candidate.DavItemId,
            candidate.Path,
            candidate.CapturedType,
            candidate.CapturedSubType,
            candidate.CapturedCreatedAt,
            candidate.Outcome.ToString(),
            candidate.Reason,
            candidate.ProcessedAt)).ToList(),
        report.Details?.Folders.Select(x => new UnlinkedCleanupFolderResponse(x.Folder, x.Links)).ToList(),
        report.Details?.UnrecognizedLinkCount,
        report.Details?.UnrecognizedLinks
            .Select(x => new UnlinkedCleanupUnrecognizedLinkResponse(x.LinkPath, x.Target)).ToList());
}

public sealed record UnlinkedCleanupFolderResponse(string Folder, int Links);

public sealed record UnlinkedCleanupUnrecognizedLinkResponse(string LinkPath, string Target);

public sealed record UnlinkedCleanupCandidateResponse(
    Guid DavItemId,
    string Path,
    int CapturedType,
    int CapturedSubType,
    DateTime CapturedCreatedAt,
    string Outcome,
    string? Reason,
    DateTimeOffset? ProcessedAt);
