using NzbWebDAV.Config;
using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Services;

public class CacheExpirationTests
{
    [Fact]
    public void PreflightExpirationCannotDeleteAConcurrentRefresh()
    {
        var clock = new InterleavingClock();
        var cache = new PreflightCache(new ConfigManager(), clock);
        cache.SetVerified("url", [1], PlaybackFastVerifier.Verdict.Available, "old");
        clock.Now += TimeSpan.FromMinutes(3);
        clock.BeforeRead = () => cache.SetVerified("url", [2], PlaybackFastVerifier.Verdict.Available, "new");

        // Pause expiry after reading the old entry, and refresh before removal.
        cache.Get("url");

        Assert.Equal("new", cache.Get("url")?.ResponderHost);
    }

    [Fact]
    public async Task FetchExpirationPreservesConcurrentRefreshAndAvoidsDuplicateDownload()
    {
        var clock = new InterleavingClock();
        var cache = new NzbFetchCoalescer(new ConfigManager(), clock);
        await cache.GetOrFetchAsync("url", _ => Task.FromResult<byte[]?>([1]), CancellationToken.None);
        clock.Now += TimeSpan.FromMinutes(3);
        clock.BeforeRead = () =>
        {
            var refresh = cache.GetOrFetchAsync("url", _ => Task.FromResult<byte[]?>([2]), CancellationToken.None);
            Assert.True(refresh.IsCompletedSuccessfully);
        };
        var duplicateFetches = 0;

        var bytes = await cache.GetOrFetchAsync("url", _ =>
        {
            duplicateFetches++;
            return Task.FromResult<byte[]?>([3]);
        }, CancellationToken.None);

        Assert.Equal([2], bytes);
        Assert.Equal(0, duplicateFetches);
    }

    [Theory]
    [InlineData("url")]
    [InlineData("history")]
    [InlineData("filename")]
    public void NegativeCacheExpirationCannotDeleteANewFailure(string kind)
    {
        var clock = new InterleavingClock();
        var cache = new CandidateNegativeCache(new ConfigManager(), clock);
        var historyId = Guid.NewGuid();
        Action mark = kind switch
        {
            "url" => () => cache.MarkFailed("url"),
            "history" => () => cache.MarkHistoryItemBroken(historyId),
            _ => () => cache.MarkFileNameBroken("Movie.mkv"),
        };
        Func<bool> isFailed = kind switch
        {
            "url" => () => cache.IsFailed("url"),
            "history" => () => cache.IsHistoryItemBroken(historyId),
            _ => () => cache.IsFileNameBroken("movie.mkv"),
        };
        mark();
        clock.Now += TimeSpan.FromMinutes(6);
        clock.BeforeRead = mark;

        isFailed();

        Assert.True(isFailed());
        clock.Now += TimeSpan.FromMinutes(5);
        Assert.False(isFailed());
        Assert.Empty(cache.SnapshotBrokenHistoryItems());
    }

    private sealed class InterleavingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public Action? BeforeRead { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            var action = BeforeRead;
            BeforeRead = null;
            action?.Invoke();
            return Now;
        }
    }
}
