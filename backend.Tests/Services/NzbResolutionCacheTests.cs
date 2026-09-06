using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Services;

public class NzbResolutionCacheTests
{
    [Fact]
    public void TokensExpireWithoutAnotherSearchAndNewGroupsRemainAvailable()
    {
        var clock = new ManualTimeProvider();
        var cache = new NzbResolutionCache(clock);
        NzbResolutionCache.Candidate[] candidates =
        [
            new() { IndexerName = "indexer", IndexerUserAgent = "test", NzbUrl = "https://example.invalid/1", Title = "first" },
            new() { IndexerName = "indexer", IndexerUserAgent = "test", NzbUrl = "https://example.invalid/2", Title = "second" },
        ];
        var oldTokens = cache.AddGroup(candidates, "movie", "profile", "movie-id");
        Assert.Same(candidates[1], cache.Get(oldTokens[1])!.Primary);

        clock.Now += TimeSpan.FromHours(23);
        var newToken = cache.AddGroup(candidates, "movie", "profile", "new-movie-id")[0];
        Assert.NotNull(cache.Get(oldTokens[0]));
        clock.Now += TimeSpan.FromHours(1);

        Assert.All(oldTokens, token => Assert.Null(cache.Get(token)));
        Assert.Equal("new-movie-id", cache.Get(newToken)!.Id);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
