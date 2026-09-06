using NzbWebDAV.Utils;
using Xunit;

namespace NzbWebDAV.Tests.Utils;

public class FilenameMatcherTests
{
    [Theory]
    [InlineData("House.S08.1080p.BluRay.REMUX.AVC.DTS-HD.MA.5.1-EPSiLON")]
    [InlineData("House.S08.1080p.BluRay.REMUX.AVC.DTS-HD.MA.5.1-EPSiLON.nzb")]
    [InlineData("House.S08.2160p.WEB-DL")]
    [InlineData("House S08 720p BluRay")]
    [InlineData("House.S08-1080P.BluRay")]
    [InlineData("House.S08")]
    public void ResolutionAfterSeasonDoesNotHideSeasonPack(string title)
    {
        Assert.Equal(new FilenameMatcher.EpisodeTag(8, null, null), FilenameMatcher.ParseEpisode(title));
    }

    [Theory]
    [InlineData("House.S08E05.1080p.BluRay", 5, null)]
    [InlineData("House.S08.E05.1080p.BluRay", 5, null)]
    [InlineData("House.S08E05-E06.1080p.BluRay", 5, 6)]
    public void EpisodeScopeStillTakesPrecedence(string title, int episode, int? end)
    {
        Assert.Equal(new FilenameMatcher.EpisodeTag(8, episode, end), FilenameMatcher.ParseEpisode(title));
    }

    [Theory]
    [InlineData("House.S08.05")]
    [InlineData("House.S08-05")]
    [InlineData("House.S08.1080")]
    [InlineData("House.S08.1080pfoo")]
    [InlineData("House.S080.1080p")]
    [InlineData("unrecognized-release")]
    public void AmbiguousOrMalformedScopeRemainsUnknown(string title)
    {
        Assert.Null(FilenameMatcher.ParseEpisode(title));
    }
}
