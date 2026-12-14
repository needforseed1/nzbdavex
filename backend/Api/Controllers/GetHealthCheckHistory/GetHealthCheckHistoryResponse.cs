using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Api.Controllers.GetHealthCheckHistory;

public class GetHealthCheckHistoryResponse : BaseApiResponse
{
    public int TotalCount { get; init; }
    public required List<HealthCheckStat> Stats { get; init; }
    public required List<HealthCheckHistoryItem> Items { get; init; }
}

public sealed record HealthCheckHistoryItem(
    Guid Id,
    DateTimeOffset CreatedAt,
    Guid DavItemId,
    string Path,
    HealthCheckResult.HealthResult Result,
    HealthCheckResult.RepairAction RepairStatus,
    string? Message,
    HealthCheckDetails? Details,
    Guid? NzbBlobId,
    string? NzbName)
{
    public HealthIssueGroup? IssueGroup { get; init; }
    public HealthCheckObservation? LatestCheck { get; init; }
}

public sealed record HealthCheckObservation(Guid Id, DateTimeOffset CreatedAt,
    HealthCheckResult.HealthResult Result, string? Message, HealthCheckDetails? Details);

public sealed record HealthIssueGroup(int? ConfirmedMissingArticles, int? RecordedFailedChecks,
    List<HealthIssueFile> Files)
{
    public Guid[] FileIds { get; init; } = [];
    public Guid? NewRecoveryResultId { get; init; }
    /// <summary>The streaming (AIOStreams) history job that owns this file; Arr cannot repair it.</summary>
    public Guid? StreamedJobId { get; init; }
}

public sealed record HealthIssueFile(Guid DavItemId, string Path, string? Message,
    List<string> MissingArticleIds, int RecordedFailedChecks);
