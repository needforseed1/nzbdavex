using NzbWebDAV.Config;

namespace NzbWebDAV.Utils;

public static class LibraryLinkScanner
{
    public sealed record DavItemLink(
        string LinkPath,
        Guid DavItemId,
        SymlinkAndStrmUtil.ISymlinkOrStrmInfo SymlinkOrStrmInfo);

    /// <summary>A library link that points into nzbdavex but names no file it can match.</summary>
    public sealed record UnrecognizedLink(string LinkPath, string Target);

    /// <summary>Recognized links under one mounted library folder.</summary>
    public sealed record FolderLinkCount(string Folder, int Links);

    public sealed record ScanResult(
        IReadOnlyList<DavItemLink> Links,
        IReadOnlyList<Guid> UniqueDavItemIds,
        string? ErrorMessage,
        IReadOnlyList<UnrecognizedLink>? Unrecognized = null,
        IReadOnlyList<FolderLinkCount>? Folders = null)
    {
        public bool IsComplete => ErrorMessage is null;
        public int RawLinkCount => Links.Count;
    }

    public static async Task<ScanResult> ScanAsync(
        ConfigManager configManager,
        Action<int>? onLinkedFileFound = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var libraryRoot = configManager.GetLibraryDir()
                              ?? throw new InvalidOperationException("Library directory is not configured.");
            var mountRoot = configManager.GetRcloneMountDir();
            var links = new List<DavItemLink>();
            var unrecognized = new List<UnrecognizedLink>();
            var rawScan = await SymlinkAndStrmUtil
                .ScanAllSymlinksAndStrmsAsync(libraryRoot, cancellationToken)
                .ConfigureAwait(false);
            if (!rawScan.IsComplete)
                return new ScanResult([], [], rawScan.ErrorMessage);

            foreach (var item in rawScan.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DavItemLink? link;
                try
                {
                    link = GetDavItemLink(item, mountRoot);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    var linkPath = item switch
                    {
                        SymlinkAndStrmUtil.SymlinkInfo symlink => symlink.SymlinkPath,
                        SymlinkAndStrmUtil.StrmInfo strm => strm.StrmPath,
                        _ => libraryRoot
                    };
                    return new ScanResult([], [], $"Failed to parse library link `{linkPath}`: {e.Message}");
                }

                if (link is null)
                {
                    if (DescribeUnrecognized(item, mountRoot) is { } missed) unrecognized.Add(missed);
                    continue;
                }
                links.Add(link);
                onLinkedFileFound?.Invoke(links.Count);
            }

            var uniqueIds = links
                .Select(x => x.DavItemId)
                .Distinct()
                .ToList();
            var mountInfo = OperatingSystem.IsLinux() && File.Exists("/proc/self/mountinfo")
                ? await File.ReadAllTextAsync("/proc/self/mountinfo", cancellationToken).ConfigureAwait(false)
                : string.Empty;
            var folders = CountLinksPerFolder(libraryRoot, mountInfo, links.Select(x => x.LinkPath));
            return new ScanResult(links, uniqueIds, null, unrecognized, folders);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            return new ScanResult([], [], e.Message);
        }
    }

    internal static DavItemLink? GetDavItemLink(
        SymlinkAndStrmUtil.ISymlinkOrStrmInfo item,
        string mountRoot)
    {
        return item switch
        {
            SymlinkAndStrmUtil.SymlinkInfo symlink => GetDavItemLink(symlink, mountRoot),
            SymlinkAndStrmUtil.StrmInfo strm => GetDavItemLink(strm),
            _ => throw new InvalidOperationException("Unknown library link type.")
        };
    }

    private static DavItemLink? GetDavItemLink(
        SymlinkAndStrmUtil.SymlinkInfo symlink,
        string mountRoot)
    {
        var linkDirectory = Path.GetDirectoryName(symlink.SymlinkPath)
                            ?? throw new InvalidOperationException($"Could not resolve parent directory for `{symlink.SymlinkPath}`.");
        var targetPath = Path.IsPathRooted(symlink.TargetPath)
            ? Path.GetFullPath(symlink.TargetPath)
            : Path.GetFullPath(symlink.TargetPath, linkDirectory);
        var normalizedMountRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mountRoot));
        var relativeTarget = Path.GetRelativePath(normalizedMountRoot, targetPath);
        if (EscapesRoot(relativeTarget)) return null;

        var parts = relativeTarget.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (parts.Length < 2 || !string.Equals(parts[0], ".ids", PathComparison)) return null;
        var id = ParseDavItemId(parts[^1], symlink.SymlinkPath);
        return new DavItemLink(symlink.SymlinkPath, id, symlink);
    }

    private static DavItemLink? GetDavItemLink(SymlinkAndStrmUtil.StrmInfo strm)
    {
        var targetUrl = new Uri(strm.TargetUrl);
        var parts = targetUrl.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3
            || !string.Equals(parts[0], "view", StringComparison.Ordinal)
            || !string.Equals(parts[1], ".ids", StringComparison.Ordinal)) return null;
        var id = ParseDavItemId(parts[^1], strm.StrmPath);
        return new DavItemLink(strm.StrmPath, id, strm);
    }

    /// <summary>
    /// A link is skipped when it does not name a file as <c>&lt;mount&gt;/.ids/&lt;id&gt;</c> or
    /// <c>/view/.ids/&lt;id&gt;</c>. Most skipped links point elsewhere and are none of our
    /// business, but one that clearly targets nzbdavex (inside the mount, an <c>.ids</c> path
    /// under another mount directory, or a <c>/view/</c> URL) leaves its file looking orphaned.
    /// </summary>
    internal static UnrecognizedLink? DescribeUnrecognized(
        SymlinkAndStrmUtil.ISymlinkOrStrmInfo item,
        string mountRoot)
    {
        switch (item)
        {
            case SymlinkAndStrmUtil.SymlinkInfo symlink:
            {
                var linkDirectory = Path.GetDirectoryName(symlink.SymlinkPath) ?? "/";
                var targetPath = Path.IsPathRooted(symlink.TargetPath)
                    ? Path.GetFullPath(symlink.TargetPath)
                    : Path.GetFullPath(symlink.TargetPath, linkDirectory);
                var normalizedMountRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mountRoot));
                var insideMount = !EscapesRoot(Path.GetRelativePath(normalizedMountRoot, targetPath));
                var parts = targetPath.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
                var idsPath = parts.Length >= 2
                              && parts.Contains(".ids", StringComparer.Ordinal)
                              && Guid.TryParse(Path.GetFileNameWithoutExtension(parts[^1]), out _);
                return insideMount || idsPath ? new UnrecognizedLink(symlink.SymlinkPath, symlink.TargetPath) : null;
            }
            case SymlinkAndStrmUtil.StrmInfo strm:
            {
                var parts = new Uri(strm.TargetUrl).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                return parts.Length > 0 && string.Equals(parts[0], "view", StringComparison.Ordinal)
                    ? new UnrecognizedLink(strm.StrmPath, strm.TargetUrl)
                    : null;
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// Counts links under each library folder mounted into the container. A folder with no
    /// links usually means its bind mount is missing, empty, or points at the wrong host path.
    /// Folders that hold an rclone download mount are aliases of it, not libraries.
    /// </summary>
    internal static IReadOnlyList<FolderLinkCount> CountLinksPerFolder(
        string libraryRoot, string mountInfo, IEnumerable<string> linkPaths)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(libraryRoot));
        var mounts = SymlinkAndStrmUtil.ParseMountInfo(mountInfo);
        var rclone = mounts.Where(x => x.FsType == "fuse.rclone").Select(x => x.MountPoint).ToArray();
        var folders = mounts
            .Where(x => x.FsType != "fuse.rclone")
            .Select(x => Path.TrimEndingDirectorySeparator(x.MountPoint))
            .Where(x => IsUnder(x, root))
            .Where(x => !rclone.Any(mount => mount == x || IsUnder(mount, x)))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(x => x.Length)
            .ToArray();

        var counts = folders.ToDictionary(x => x, _ => 0, StringComparer.Ordinal);
        var elsewhere = 0;
        foreach (var linkPath in linkPaths)
        {
            var folder = folders.FirstOrDefault(x => IsUnder(linkPath, x));
            if (folder is null) elsewhere++;
            else counts[folder]++;
        }

        var result = counts
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => new FolderLinkCount(x.Key, x.Value))
            .ToList();
        if (elsewhere > 0 || result.Count == 0) result.Insert(0, new FolderLinkCount(root, elsewhere));
        return result;

        static bool IsUnder(string path, string parent) =>
            path.StartsWith(parent.TrimEnd('/') + "/", StringComparison.Ordinal);
    }

    private static Guid ParseDavItemId(string pathSegment, string linkPath)
    {
        var idText = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(pathSegment));
        return Guid.TryParse(idText, out var id)
            ? id
            : throw new InvalidDataException($"Library link `{linkPath}` has an invalid dav-item id.");
    }

    private static bool EscapesRoot(string relativePath)
    {
        return relativePath == ".."
               || relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", PathComparison)
               || Path.IsPathRooted(relativePath);
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
}
