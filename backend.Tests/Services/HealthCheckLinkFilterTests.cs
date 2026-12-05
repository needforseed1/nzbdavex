using NzbWebDAV.Services;
using static NzbWebDAV.Utils.LibraryLinkScanner;

namespace NzbWebDAV.Tests.Services;

public class HealthCheckLinkFilterTests
{
    private static readonly Guid[] Released = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();

    private static ScanResult Scan(int linked, string? error = null,
        IReadOnlyList<UnrecognizedLink>? unrecognized = null, IReadOnlyList<FolderLinkCount>? folders = null) =>
        new([], Released.Take(linked).ToArray(), error, unrecognized ?? [], folders ?? [new("/library/tv", linked)]);

    [Fact]
    public void TrustedScanSkipsOnlyReleasedFilesWithoutALink()
    {
        var (skipped, reason) = HealthCheckLinkFilter.Evaluate(Scan(linked: 8), Released);

        Assert.Null(reason);
        Assert.Equal(Released.Skip(8).ToHashSet(), skipped);
    }

    [Fact]
    public void FailedScanChecksEverything()
    {
        var (skipped, reason) = HealthCheckLinkFilter.Evaluate(Scan(linked: 0, error: "find: Permission denied"), Released);

        Assert.Empty(skipped);
        Assert.Contains("Permission denied", reason);
    }

    [Fact]
    public void UnmatchedLinksIntoNzbdavexCheckEverything()
    {
        // A link the scanner cannot match may belong to a file that looks unlinked.
        var (skipped, reason) = HealthCheckLinkFilter.Evaluate(
            Scan(linked: 8, unrecognized: [new("/library/tv/show.mkv", "/mnt/other/.ids/x")]), Released);

        Assert.Empty(skipped);
        Assert.Contains("match no file", reason);
    }

    [Fact]
    public void LibraryFolderWithoutLinksChecksEverything()
    {
        // A missing or empty bind looks exactly like a folder whose files were all removed.
        var (skipped, reason) = HealthCheckLinkFilter.Evaluate(
            Scan(linked: 8, folders: [new("/library/tv", 8), new("/library/movies", 0)]), Released);

        Assert.Empty(skipped);
        Assert.Contains("/library/movies", reason);
    }

    [Fact]
    public void MostFilesLookingUnlinkedChecksEverything()
    {
        var (skipped, reason) = HealthCheckLinkFilter.Evaluate(Scan(linked: 4), Released);

        Assert.Empty(skipped);
        Assert.Contains("6 of 10", reason);
    }

    [Fact]
    public void TrustBasisPreventsUnimportedExtrasFromDisablingFilterWhileStillSkippingThem()
    {
        var extras = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        var allReleased = Released.Concat(extras).ToArray();
        var (skipped, reason) = HealthCheckLinkFilter.Evaluate(Scan(linked: 8), allReleased, trustBasis: Released);

        Assert.Null(reason);
        Assert.Equal(Released.Skip(8).Concat(extras).ToHashSet(), skipped);
    }
}
