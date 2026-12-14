using NzbWebDAV.Config;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Tests.Utils;

public sealed class LibraryLinkScannerTests
{
    [Fact]
    public async Task ScanReturnsUniqueDavItemIdsAndResolvesRelativeSymlinks()
    {
        using var fixture = new LibraryFixture();
        var firstId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var secondId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        fixture.AddAbsoluteSymlink("movie-one.mkv", firstId);
        fixture.AddAbsoluteSymlink("duplicate-movie-one.mkv", firstId);
        fixture.AddRelativeSymlink("movie-two.mkv", secondId);

        var result = await LibraryLinkScanner.ScanAsync(fixture.Config);

        Assert.True(result.IsComplete, result.ErrorMessage);
        Assert.Equal(3, result.RawLinkCount);
        Assert.Equal([firstId, secondId], result.UniqueDavItemIds.Order());
    }

    [Fact]
    public async Task LinksIntoNzbdavexThatNameNoFileAreReported()
    {
        // These leave their files looking orphaned: a content path inside the mount, an
        // .ids link under another mount directory, and a /view/ URL that is not /view/.ids/.
        using var fixture = new LibraryFixture();
        var id = Guid.Parse("44444444-4444-4444-4444-444444444444");
        fixture.AddAbsoluteSymlink("recognized.mkv", id);
        var contentPath = fixture.AddSymlinkTo("content-path.mkv", Path.Combine(fixture.MountDirectory, "content", "tv", "a.mkv"));
        var otherMount = fixture.AddSymlinkTo("old-mount.mkv", $"/old/mount/.ids/5/5/5/5/5/{Guid.NewGuid()}");
        var viewContent = fixture.AddStrm("view-content.strm", "http://nzbdavex:3000/view/content/tv/a.mkv");
        fixture.AddSymlinkTo("real-file.mkv", "/downloads/complete/a.mkv");
        fixture.AddStrm("other-service.strm", "http://jellyfin:8096/videos/abc/stream");

        var result = await LibraryLinkScanner.ScanAsync(fixture.Config);

        Assert.True(result.IsComplete, result.ErrorMessage);
        Assert.Equal([id], result.UniqueDavItemIds);
        Assert.Equal([contentPath, otherMount, viewContent], result.Unrecognized!.Select(x => x.LinkPath).Order());
    }

    [Fact]
    public void LinksAreCountedPerMountedLibraryFolder()
    {
        const string mountInfo = """
            1 0 0:1 / /user/media/tv ro - fuse.shfs shfs rw
            2 0 0:2 / /user/media/movie ro - fuse.shfs shfs rw
            3 0 0:3 / /user/media/barnefilm ro - fuse.shfs shfs rw
            4 0 0:4 / /user/media/remote rw - xfs /dev/sdb1 rw
            5 0 0:5 / /user/media/remote/mount rw - fuse.rclone davex: rw
            6 0 0:6 / /proc rw - proc proc rw
            7 0 0:7 / /user/media/remote/infinidysk rw - fuse infinidysk rw
            8 0 0:8 / /user/media/remote/infinidysk/nested ro - xfs /dev/sdb2 rw
            """;

        var folders = LibraryLinkScanner.CountLinksPerFolder("/user/media", mountInfo, [
            "/user/media/tv/Show/S01/a.mkv", "/user/media/tv/Show/S01/b.mkv", "/user/media/movie/Film/f.mkv",
        ]);

        // An empty bind shows as a folder with no links; the rclone alias is not a library.
        Assert.Equal(
            [("/user/media/barnefilm", 0), ("/user/media/movie", 1), ("/user/media/tv", 2)],
            folders.Select(x => (x.Folder, x.Links)));
    }

    [Fact]
    public void LinksOutsideMountedFoldersCountUnderTheLibraryRoot()
    {
        var folders = LibraryLinkScanner.CountLinksPerFolder("/library", "", ["/library/tv/a.mkv"]);

        Assert.Equal([("/library", 1)], folders.Select(x => (x.Folder, x.Links)));
    }

    [Fact]
    public async Task ScanFailsClosedWhenLibraryTraversalCannotStart()
    {
        var config = new ConfigManager();
        config.ApplyChanges(new Dictionary<string, string?>
        {
            ["media.library-dir"] = Path.Combine(Path.GetTempPath(), $"missing-library-{Guid.NewGuid():N}"),
        });

        var result = await LibraryLinkScanner.ScanAsync(config);

        Assert.False(result.IsComplete);
        Assert.Empty(result.Links);
        Assert.NotEmpty(result.ErrorMessage!);
    }

    [Fact]
    public async Task ScanFailsClosedWhenAnNzbdavStrmIsMalformed()
    {
        using var fixture = new LibraryFixture();
        fixture.AddStrm("broken.strm", "not an absolute URL");

        var result = await LibraryLinkScanner.ScanAsync(fixture.Config);

        Assert.False(result.IsComplete);
        Assert.Empty(result.Links);
        Assert.Contains("broken.strm", result.ErrorMessage);
    }

    [Fact]
    public async Task LinkLookupDistinguishesDiscoveryFailureFromMissingLink()
    {
        var config = new ConfigManager();
        config.ApplyChanges(new Dictionary<string, string?>
        {
            ["media.library-dir"] = Path.Combine(Path.GetTempPath(), $"missing-library-{Guid.NewGuid():N}"),
        });
        var davItem = new DavItem { Id = Guid.NewGuid(), Path = "/content/missing.mkv" };

        var result = await OrganizedLinksUtil.GetLinkAsync(davItem, config);

        Assert.False(result.IsComplete);
        Assert.Null(result.LinkPath);
        Assert.NotNull(result.ErrorMessage);
    }

    [Fact]
    public async Task LinkLookupRescansWhenCachedLinkWasRemoved()
    {
        using var fixture = new LibraryFixture();
        var davItem = new DavItem
        {
            Id = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            Path = "/content/movie-three.mkv"
        };
        var linkPath = fixture.AddAbsoluteSymlink("movie-three.mkv", davItem.Id);
        var first = await OrganizedLinksUtil.GetLinkAsync(davItem, fixture.Config);
        Assert.Equal(linkPath, first.LinkPath);
        File.Delete(linkPath);

        var second = await OrganizedLinksUtil.GetLinkAsync(davItem, fixture.Config);

        Assert.True(second.IsComplete, second.ErrorMessage);
        Assert.Null(second.LinkPath);
    }

    private sealed class LibraryFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("nzbdavex-library-scan-");
        private readonly string _mountDirectory;
        private readonly string _libraryDirectory;

        public LibraryFixture()
        {
            _mountDirectory = Directory.CreateDirectory(Path.Combine(_root.FullName, "mount")).FullName;
            _libraryDirectory = Directory.CreateDirectory(Path.Combine(_root.FullName, "library")).FullName;
            Config = new ConfigManager();
            Config.ApplyChanges(new Dictionary<string, string?>
            {
                ["media.library-dir"] = _libraryDirectory,
                ["rclone.mount-dir"] = _mountDirectory,
            });
        }

        public ConfigManager Config { get; }

        public string MountDirectory => _mountDirectory;

        public string AddSymlinkTo(string name, string target)
        {
            var linkPath = Path.Combine(_libraryDirectory, name);
            File.CreateSymbolicLink(linkPath, target);
            return linkPath;
        }

        public string AddAbsoluteSymlink(string name, Guid davItemId)
        {
            var target = GetTarget(davItemId);
            var linkPath = Path.Combine(_libraryDirectory, name);
            File.CreateSymbolicLink(linkPath, target);
            return linkPath;
        }

        public void AddRelativeSymlink(string name, Guid davItemId)
        {
            var linkPath = Path.Combine(_libraryDirectory, name);
            var target = Path.GetRelativePath(_libraryDirectory, GetTarget(davItemId));
            File.CreateSymbolicLink(linkPath, target);
        }

        public string AddStrm(string name, string contents)
        {
            var path = Path.Combine(_libraryDirectory, name);
            File.WriteAllText(path, contents);
            return path;
        }

        private string GetTarget(Guid davItemId)
        {
            var parts = new[] { _mountDirectory, ".ids" }
                .Concat(davItemId.ToString()[..5].Select(x => x.ToString()))
                .Append(davItemId.ToString())
                .ToArray();
            return Path.Combine(parts);
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
