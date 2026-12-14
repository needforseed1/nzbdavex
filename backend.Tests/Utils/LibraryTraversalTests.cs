using System.Diagnostics;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Tests.Utils;

public class LibraryTraversalTests
{
    [Fact]
    public void SkipsRcloneAliasesButNotUnraidLibraryBindsOrSiblingPaths()
    {
        var arguments = SymlinkAndStrmUtil.LibraryTraversalArguments("/user/media", """
            1 0 0:1 / /user/media/tv ro - fuse.shfs shfs rw
            2 0 0:2 / /user/media/movie ro - fuse.shfs shfs rw
            3 0 0:3 / /user/media/remote/mount rw - fuse.rclone davex: rw
            4 0 0:4 / /user/media-other/mount rw - fuse.rclone davex: rw
            5 0 0:5 / /user/media/infinidysk rw - fuse other rw
            6 0 0:6 / /user/media/remote/other rw - fuse infinidysk-other rw
            7 0 0:7 / /user/media/remote/infinidysk rw shared:13 - fuse infinidysk rw
            """);
        Assert.Contains("/user/media/remote/mount", arguments);
        Assert.Contains("/user/media/remote/infinidysk", arguments);
        Assert.DoesNotContain("/user/media/infinidysk", arguments);
        Assert.DoesNotContain("/user/media/remote/other", arguments);
        Assert.Contains("-prune", arguments);
        Assert.DoesNotContain("/user/media/tv", arguments);
        Assert.DoesNotContain("/user/media/movie", arguments);
        Assert.DoesNotContain("/user/media-other/mount", arguments);
        Assert.DoesNotContain("-xdev", arguments);
    }

    [Theory]
    [InlineData("/remote/mount")]
    [InlineData("/remote/mount/content")]
    public void RejectsLibraryRootsInsideDownloadMount(string root) =>
        Assert.Throws<InvalidOperationException>(() => SymlinkAndStrmUtil.LibraryTraversalArguments(root,
            "1 0 0:1 / /remote/mount rw - fuse.rclone davex: rw"));

    [Theory]
    [InlineData("fuse.rclone davex:")]
    [InlineData("fuse infinidysk")]
    [InlineData("fuse.infinidysk remote")]
    public async Task FindExpressionExcludesRemoteLinksAndHandlesEscapedMountPaths(string filesystem)
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "library-scan-" + Guid.NewGuid());
        var remote = Path.Combine(root, "remote [one]");
        Directory.CreateDirectory(remote);
        Directory.CreateDirectory(Path.Combine(root, "tv"));
        try
        {
            var libraryLink = Path.Combine(root, "tv", "episode.mkv");
            File.CreateSymbolicLink(libraryLink, "/missing/library-target");
            File.CreateSymbolicLink(Path.Combine(remote, "download.mkv"), "/missing/download-target");
            var mountPath = remote.Replace(" ", @"\040");
            var mountInfo = $"1 0 0:1 / {mountPath} rw - {filesystem} rw";
            Assert.Throws<InvalidOperationException>(() =>
                SymlinkAndStrmUtil.LibraryTraversalArguments(Path.Combine(remote, "content"), mountInfo));
            var arguments = SymlinkAndStrmUtil.LibraryTraversalArguments(root, mountInfo);
            var start = new ProcessStartInfo("find") { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
            Assert.Equal(libraryLink + "\0", output);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
