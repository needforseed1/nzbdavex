using NzbWebDAV.Services;
using SharpCompress.Common.Rar;

namespace NzbWebDAV.Tests.Services;

public class LazyRarResolutionMetricsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReportingFailureCannotFaultPlaybackAndStillClearsKeys(bool workOutlivesCaller)
    {
        var rar3 = new Rar3DerivedKeyCache();
        var rar5 = new Rar5DerivedKeyCache();
        var reports = 0;
        var metrics = new LazyRarResolutionMetrics(Guid.NewGuid(), rar3, rar5, _ =>
        {
            reports++;
            throw new InvalidOperationException("Reporting sink failed");
        });
        var work = metrics.StartWork();
        var key3 = rar3.GetOrCreate("test", [1], () => new Rar3DerivedKeyMaterial([3], [4]));
        var key5 = rar5.GetOrCreate("test", [2], 1, () => [[5]]);

        var exception = Record.Exception(() =>
        {
            if (workOutlivesCaller)
            {
                metrics.Finish("cancelled");
                work.Dispose();
            }
            else
            {
                work.Dispose();
                metrics.Finish("completed");
            }
        });

        Assert.Null(exception);
        Assert.Equal(1, reports);
        Assert.Equal((byte)0, key3.Key[0]);
        Assert.Equal((byte)0, key3.InitV[0]);
        Assert.Equal((byte)0, key5[0][0]);
    }

    [Fact]
    public void CancelledWaiterDefersSummaryAndKeyCleanupUntilSharedWorkDrains()
    {
        var rar3 = new Rar3DerivedKeyCache();
        var rar5 = new Rar5DerivedKeyCache();
        var summaries = new List<LazyRarResolutionMetrics.Summary>();
        var metrics = new LazyRarResolutionMetrics(Guid.NewGuid(), rar3, rar5, summaries.Add);
        var first = metrics.StartWork();
        var second = metrics.StartWork();
        metrics.Finish("cancelled");
        first.Dispose();
        Assert.Empty(summaries);

        // The abandoned waiter's shared resolution can still derive and use
        // keys, and those late derivations must appear in its final summary.
        var key3 = rar3.GetOrCreate("test", [1], () => new Rar3DerivedKeyMaterial([3], [4]));
        var key5 = rar5.GetOrCreate("test", [2], 1, () => [[5]]);
        Assert.Equal((byte)3, key3.Key[0]);
        Assert.Equal((byte)5, key5[0][0]);
        second.Dispose();
        var summary = Assert.Single(summaries);
        Assert.Equal("cancelled", summary.CallerOutcome);
        Assert.Equal(2, summary.StartedParts);
        Assert.Equal(1, summary.Rar3Derivations);
        Assert.Equal(1, summary.Rar5Derivations);
        Assert.True(summary.WorkLifetimeMs >= summary.CallerElapsedMs);
        Assert.Equal((byte)0, key3.Key[0]);
        Assert.Equal((byte)0, key3.InitV[0]);
        Assert.Equal((byte)0, key5[0][0]);
        Assert.Throws<ObjectDisposedException>(() =>
            rar3.GetOrCreate("test", [1], () => throw new Exception("Already disposed")));
        Assert.Throws<ObjectDisposedException>(() =>
            rar5.GetOrCreate("test", [2], 1, () => throw new Exception("Already disposed")));
        second.Dispose();
        metrics.Finish("completed");
        Assert.Single(summaries);
    }

    [Fact]
    public void SummaryDistinguishesReusedEvidenceFromFreshParsingAndRepair()
    {
        var summaries = new List<LazyRarResolutionMetrics.Summary>();
        var metrics = new LazyRarResolutionMetrics(Guid.NewGuid(), null, null, summaries.Add);
        using (metrics.StartWork())
        {
            metrics.RecordWarmupReuse();
            using (metrics.BoundsRepair()) { }
        }
        using (metrics.StartWork())
        {
            using (metrics.CachedPrefix()) { }
            using (metrics.NetworkHeader()) { }
        }
        Assert.Empty(summaries);
        metrics.Finish("completed");
        var summary = Assert.Single(summaries);
        Assert.Equal(2, summary.StartedParts);
        Assert.Equal(1, summary.WarmupReusedParts);
        Assert.Equal(1, summary.CachedPrefixAttempts);
        Assert.Equal(1, summary.NetworkHeaderAttempts);
        Assert.Equal(1, summary.BoundsRepairAttempts);
        Assert.Equal(0, summary.Rar3Derivations);
        Assert.Equal(0, summary.Rar5Derivations);
    }
}
