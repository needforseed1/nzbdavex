namespace NzbWebDAV.Api.Controllers.GetHealthCheckUpcoming;

public class GetHealthCheckUpcomingResponse : BaseApiResponse
{
    public bool AutomaticEnabled { get; init; } = true;
    public required BucketSummary DueNow { get; init; }
    public required BucketSummary Next24Hours { get; init; }
    public int TotalCount { get; init; }
    public List<UpcomingNzbItem> Items { get; init; } = [];

    public sealed record BucketSummary(int NzbCount, int FileCount, long TotalBytes);

    public sealed class UpcomingNzbItem
    {
        public required string GroupKey { get; init; }
        public required string Path { get; init; }
        public int FileCount { get; init; }
        public int DueFileCount { get; init; }
        public long TotalBytes { get; init; }
        public required string Status { get; init; }
        public DateTimeOffset? NextCheckAt { get; init; }
    }
}
