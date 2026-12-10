namespace NzbWebDAV.Services.Benchmark;

public static class HealthPipelineRecommendation
{
    private const double NearBestFraction = 0.95;

    public static int? Select(IReadOnlyCollection<BenchmarkHealthPipeliningPoint> points)
    {
        // Depth 1 is sequential (non-pipelined) and serves as the correctness
        // baseline; only pipelined depths (> 1) qualify for a pipelining recommendation.
        var reliable = points
            .Where(x => x.Depth > 1 && x.Reliable && x.StatsPerSecond > 0)
            .ToList();
        if (reliable.Count == 0) return null;

        var nearBestRate = reliable.Max(x => x.StatsPerSecond) * NearBestFraction;
        return reliable
            .Where(x => x.StatsPerSecond >= nearBestRate)
            .Min(x => x.Depth);
    }
}
