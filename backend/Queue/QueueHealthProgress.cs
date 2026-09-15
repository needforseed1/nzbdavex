namespace NzbWebDAV.Queue;

// A verified article is progress even when the displayed percentage is unchanged.
internal sealed class QueueHealthProgress(
    int totalArticles,
    IProgress<int?> percentageProgress,
    Action? progressActivity) : IProgress<int>
{
    private readonly Lock _lock = new();
    private int _highestVerifiedCount;

    public void Report(int verifiedCount)
    {
        lock (_lock)
        {
            if (verifiedCount <= _highestVerifiedCount) return;
            _highestVerifiedCount = verifiedCount;
            progressActivity?.Invoke();
            percentageProgress.Report(totalArticles > 0
                ? (int)Math.Clamp((long)verifiedCount * 100 / totalArticles, 0, 100)
                : 100);
        }
    }
}
