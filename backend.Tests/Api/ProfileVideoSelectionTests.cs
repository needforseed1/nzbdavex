using NzbWebDAV.Api.Controllers.Profiles;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Api;

public class ProfileVideoSelectionTests
{
    [Theory]
    [InlineData("Show.S01E01.mkv")]
    [InlineData("Show.S02E02.mkv")]
    [InlineData("Show.1x01.mkv")]
    [InlineData("Show.Season.2.mkv")]
    public void DoesNotSubstituteAKnownDifferentEpisodeWhenTheRequestedEpisodeIsAbsent(string name)
    {
        Assert.Null(ProfilePlayController.SelectBestVideo([Video(name)], SeriesEntry()));
    }

    [Theory]
    [InlineData("Show.S01E02.mkv")]
    [InlineData("Show.S01E01-E03.mkv")]
    [InlineData("Show.1x01-03.mkv")]
    public void SelectsTheRequestedEpisodeOrAMultiEpisodeFileContainingIt(string name)
    {
        var matching = Video(name, 10);
        var result = ProfilePlayController.SelectBestVideo(
            [Video("Show.S01E01.mkv", 1000), matching], SeriesEntry());
        Assert.Same(matching, result);
    }

    [Fact]
    public void UntaggedVideoKeepsTitleMatchingFallback()
    {
        var video = Video("Show.mkv");
        Assert.Same(video, ProfilePlayController.SelectBestVideo(
            [Video("Show.S02E02.mkv", 1000), video], SeriesEntry()));
    }

    [Fact]
    public void MatchingSampleDoesNotMakeADifferentEpisodePlayable()
    {
        Assert.Null(ProfilePlayController.SelectBestVideo(
            [Video("Show.S01E02.sample.mkv"), Video("Show.S01E03.mkv")], SeriesEntry()));
    }

    private static NzbResolutionCache.Entry SeriesEntry() => new()
    {
        Candidates = [new NzbResolutionCache.Candidate
        {
            Title = "Show.S01.1080p", IndexerName = "test", IndexerUserAgent = "test", NzbUrl = "http://test/nzb",
        }],
        StartIndex = 0, Type = "series", Id = "tt1234567:1:2", ProfileToken = "test", CreatedAt = DateTime.UtcNow,
    };

    private static DavItem Video(string name, long size = 100) => new()
    {
        Id = Guid.NewGuid(), Name = name, FileSize = size, Type = DavItem.ItemType.UsenetFile,
    };
}
