namespace NzbWebDAV.Database.Models.Metrics;

public class ProviderHourly
{
    public long Hour { get; set; }
    public string Provider { get; set; } = null!;
    public long Articles { get; set; }
    public long BytesFetched { get; set; }
    // Every non-Ok fetch, including Missing.
    public long Errors { get; set; }
    // The provider answered that it does not have the article.
    public long Missing { get; set; }
    public long Retries { get; set; }
    public long FailoverSaves { get; set; }
    public long SumDurationMs { get; set; }
    public int? P95DurationMs { get; set; }
}
