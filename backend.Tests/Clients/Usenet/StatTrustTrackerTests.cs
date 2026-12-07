using NzbWebDAV.Clients.Usenet;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class StatTrustTrackerTests
{
    [Fact]
    public void TripsUntrustedAtThresholdAndNormalizesHost()
    {
        var nowMs = 1_000_000L;
        var tracker = new StatTrustTracker(() => nowMs);

        // 9 hits + 3 lies = 3/12 = 25% -> trips at sample 12.
        for (var i = 0; i < 9; i++)
        {
            tracker.RecordStatFound("News.Example.COM", $"seg-ok-{i}");
            tracker.RecordBodyOutcome("news.example.com", $"seg-ok-{i}", found: true);
        }
        Assert.False(tracker.IsStatUntrusted("news.example.com"));

        for (var i = 0; i < 2; i++)
        {
            tracker.RecordStatFound("news.example.com", $"seg-lie-{i}");
            tracker.RecordBodyOutcome("news.example.com", $"seg-lie-{i}", found: false);
        }
        Assert.False(tracker.IsStatUntrusted("news.example.com"));

        tracker.RecordStatFound("news.example.com", "seg-lie-2");
        tracker.RecordBodyOutcome("news.example.com", "seg-lie-2", found: false);

        Assert.True(tracker.IsStatUntrusted("NEWS.EXAMPLE.COM"));
        Assert.True(tracker.TryGetHostStatus("news.example.com", out var snap));
        Assert.True(snap.Untrusted);
        Assert.Equal(12, snap.CorrelatedSamples);
        Assert.Equal(3, snap.WindowLies);
        Assert.Equal(0.25, snap.LieRate, precision: 4);
    }

    [Fact]
    public void ConsumesSlotOnFirstBodyOutcomeSoRetriesDoNotDoubleCount()
    {
        var nowMs = 1_000_000L;
        var tracker = new StatTrustTracker(() => nowMs);

        tracker.RecordStatFound("news.example.com", "seg-1");
        for (var i = 0; i < 20; i++)
            tracker.RecordBodyOutcome("news.example.com", "seg-1", found: false);

        Assert.False(tracker.IsStatUntrusted("news.example.com"));
        Assert.True(tracker.TryGetHostStatus("news.example.com", out var snap));
        Assert.Equal(1, snap.CorrelatedSamples);
        Assert.Equal(1, snap.TotalLies);
    }

    [Fact]
    public void IgnoresStaleStatEntriesPastCorrelationWindow()
    {
        var nowMs = 1_000_000L;
        var tracker = new StatTrustTracker(() => nowMs, correlationWindow: TimeSpan.FromMinutes(10));

        tracker.RecordStatFoundBatch("news.example.com", Enumerable.Range(0, 20).Select(i => $"seg-{i}").ToList());
        nowMs += (long)TimeSpan.FromMinutes(11).TotalMilliseconds;

        for (var i = 0; i < 20; i++)
            tracker.RecordBodyOutcome("news.example.com", $"seg-{i}", found: false);

        Assert.False(tracker.IsStatUntrusted("news.example.com"));
        Assert.True(tracker.TryGetHostStatus("news.example.com", out var snap));
        Assert.Equal(0, snap.CorrelatedSamples);
    }

    [Fact]
    public void RecoversAfterCooldownAndCleanHalfOpenProbeOrDoublesCooldown()
    {
        var nowMs = 1_000_000L;
        var tracker = new StatTrustTracker(
            () => nowMs,
            initialCooldown: TimeSpan.FromMinutes(10),
            maxCooldown: TimeSpan.FromMinutes(40));

        // Trip untrusted with 12/12 lies.
        for (var i = 0; i < 12; i++)
        {
            tracker.RecordStatFound("news.example.com", $"trip-{i}");
            tracker.RecordBodyOutcome("news.example.com", $"trip-{i}", found: false);
        }
        Assert.True(tracker.IsStatUntrusted("news.example.com"));

        // Still untrusted before cooldown elapses.
        nowMs += (long)TimeSpan.FromMinutes(9).TotalMilliseconds;
        Assert.True(tracker.IsStatUntrusted("news.example.com"));

        // Cooldown elapses -> transitions to HalfOpen (returns false so probe can run).
        nowMs += (long)TimeSpan.FromMinutes(2).TotalMilliseconds;
        Assert.False(tracker.IsStatUntrusted("news.example.com"));

        // Failing half-open probe re-trips with doubled cooldown (20 minutes).
        for (var i = 0; i < StatTrustTracker.HalfOpenProbeSamples; i++)
        {
            tracker.RecordStatFound("news.example.com", $"half-fail-{i}");
            tracker.RecordBodyOutcome("news.example.com", $"half-fail-{i}", found: false);
        }
        Assert.True(tracker.IsStatUntrusted("news.example.com"));

        nowMs += (long)TimeSpan.FromMinutes(15).TotalMilliseconds;
        Assert.True(tracker.IsStatUntrusted("news.example.com"));

        // Second cooldown elapses -> clean half-open probe restores Trusted.
        nowMs += (long)TimeSpan.FromMinutes(6).TotalMilliseconds;
        Assert.False(tracker.IsStatUntrusted("news.example.com"));
        for (var i = 0; i < StatTrustTracker.HalfOpenProbeSamples; i++)
        {
            tracker.RecordStatFound("news.example.com", $"half-ok-{i}");
            tracker.RecordBodyOutcome("news.example.com", $"half-ok-{i}", found: true);
        }
        Assert.False(tracker.IsStatUntrusted("news.example.com"));
        Assert.True(tracker.TryGetHostStatus("news.example.com", out var snap));
        Assert.False(snap.Untrusted);
    }

    [Fact]
    public void UncorrelatedBodyMissesDoNotAffectTrust()
    {
        var tracker = new StatTrustTracker();

        for (var i = 0; i < 25; i++)
            tracker.RecordBodyOutcome("news.example.com", $"never-statted-{i}", found: false);

        Assert.False(tracker.IsStatUntrusted("news.example.com"));
        Assert.False(tracker.TryGetHostStatus("news.example.com", out _));
    }
}
