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
    IReadOnlyList<UnlinkedCleanupCandidateResponse> Candidates)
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
            candidate.ProcessedAt)).ToList());
}

public sealed record UnlinkedCleanupCandidateResponse(
    Guid DavItemId,
    string Path,
    int CapturedType,
    int CapturedSubType,
    DateTime CapturedCreatedAt,
    string Outcome,
    string? Reason,
    DateTimeOffset? ProcessedAt);
