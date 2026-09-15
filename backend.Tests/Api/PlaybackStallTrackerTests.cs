using NzbWebDAV.Api.Controllers.Profiles;
using NzbWebDAV.Queue;

namespace NzbWebDAV.Tests.Api;

public class PlaybackStallTrackerTests
{
    private static readonly QueueActivitySnapshot Initial = new(100, 0, 0, 0, 0, "processors");

    [Theory]
    [InlineData("health")]
    [InlineData("raw-health")]
    [InlineData("bytes")]
    [InlineData("articles")]
    public void ForwardProgressSurvivesTheFormerFiveSecondCeiling(string signal)
    {
        var tracker = new PlaybackStallTracker(TimeSpan.FromSeconds(2));
        for (var seconds = 0; seconds <= 20; seconds++)
        {
            var snapshot = signal switch
            {
                "health" => Initial with { HealthPercentage = seconds },
                "raw-health" => Initial with { ActivityVersion = seconds },
                "bytes" => Initial with { Bytes = seconds * 1024 },
                _ => Initial with { Articles = seconds }
            };
            Assert.False(tracker.IsStalled(snapshot, TimeSpan.FromSeconds(seconds)));
        }
    }

    [Fact]
    public void RepeatedProgressDoesNotKeepStalledWorkAlive()
    {
        var tracker = new PlaybackStallTracker(TimeSpan.FromSeconds(2));
        Assert.False(tracker.IsStalled(Initial, TimeSpan.Zero));
        Assert.False(tracker.IsStalled(Initial with { }, TimeSpan.FromSeconds(1)));
        Assert.True(tracker.IsStalled(Initial with { }, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void RegressingCountersAndReturningToTheHighWaterMarkAreNotProgress()
    {
        var tracker = new PlaybackStallTracker(TimeSpan.FromSeconds(2));
        var snapshot = Initial with { HealthPercentage = 10, ActivityVersion = 10, Articles = 10, Bytes = 1024 };
        Assert.False(tracker.IsStalled(snapshot, TimeSpan.Zero));
        Assert.False(tracker.IsStalled(snapshot with
        {
            PrepPercentage = 90, HealthPercentage = 9, ActivityVersion = 9, Articles = 9, Bytes = 1000
        }, TimeSpan.FromSeconds(1)));
        Assert.True(tracker.IsStalled(snapshot, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void WaitingDoesNotConsumeTheStallWindowAndReadmissionStartsAFreshWindow()
    {
        var tracker = new PlaybackStallTracker(TimeSpan.FromSeconds(2));
        Assert.False(tracker.IsStalled(null, TimeSpan.FromSeconds(30)));
        Assert.False(tracker.IsStalled(Initial, TimeSpan.FromSeconds(31)));
        Assert.False(tracker.IsStalled(null, TimeSpan.FromSeconds(32)));
        Assert.False(tracker.IsStalled(Initial, TimeSpan.FromSeconds(40)));
        Assert.True(tracker.IsStalled(Initial, TimeSpan.FromSeconds(42)));
    }

    [Fact]
    public void StageTransitionsAndHealthCompletionResetTheWindow()
    {
        var tracker = new PlaybackStallTracker(TimeSpan.FromSeconds(2));
        Assert.False(tracker.IsStalled(Initial, TimeSpan.Zero));
        var health = Initial with { PrepStage = "health" };
        Assert.False(tracker.IsStalled(health, TimeSpan.FromSeconds(1.5)));
        var completed = health with { HealthPercentage = null };
        Assert.False(tracker.IsStalled(completed, TimeSpan.FromSeconds(3)));
        var importing = completed with { PrepStage = "import" };
        Assert.False(tracker.IsStalled(importing, TimeSpan.FromSeconds(4.5)));
        Assert.True(tracker.IsStalled(importing, TimeSpan.FromSeconds(6.5)));
    }
}
