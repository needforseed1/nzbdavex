using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace NzbWebDAV.Utils;

public static class SymlinkAndStrmUtil
{
    private static readonly bool IsLinux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

    public sealed record ScanResult(IReadOnlyList<ISymlinkOrStrmInfo> Items, string? ErrorMessage)
    {
        public bool IsComplete => ErrorMessage is null;
    }

    public static async Task<ScanResult> ScanAllSymlinksAndStrmsAsync(
        string directoryPath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var items = IsLinux
                ? await ScanAllSymlinksAndStrmsLinuxAsync(directoryPath, cancellationToken).ConfigureAwait(false)
                : GetAllSymlinksAndStrmsWindows(directoryPath).ToList();
            return new ScanResult(items, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            return new ScanResult([], e.Message);
        }
    }

    private static async Task<List<ISymlinkOrStrmInfo>> ScanAllSymlinksAndStrmsLinuxAsync(
        string directoryPath,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "find",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        var mountInfo = await File.ReadAllTextAsync("/proc/self/mountinfo", cancellationToken).ConfigureAwait(false);
        foreach (var argument in LibraryTraversalArguments(directoryPath, mountInfo))
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("Could not start library traversal.");
        await using var output = new MemoryStream();
        var outputTask = process.StandardOutput.BaseStream.CopyToAsync(output, cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await Task.WhenAll(outputTask, errorTask, process.WaitForExitAsync(cancellationToken)).ConfigureAwait(false);

        var error = await errorTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new IOException($"Library traversal failed with exit code {process.ExitCode}: {error.Trim()}");

        var paths = Encoding.UTF8.GetString(output.ToArray())
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var items = new List<ISymlinkOrStrmInfo>(paths.Length);
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = Path.GetFullPath(path);
            try
            {
                if (fullPath.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
                {
                    items.Add(new StrmInfo
                    {
                        StrmPath = fullPath,
                        TargetUrl = (await File.ReadAllTextAsync(fullPath, cancellationToken).ConfigureAwait(false)).Trim()
                    });
                    continue;
                }

                var target = new FileInfo(fullPath).LinkTarget
                             ?? throw new IOException("Symbolic link has no target.");
                items.Add(new SymlinkInfo { SymlinkPath = fullPath, TargetPath = target });
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new IOException($"Failed to read library link `{fullPath}`: {e.Message}", e);
            }
        }

        return items;
    }

    internal static IReadOnlyList<string> LibraryTraversalArguments(string directoryPath, string mountInfo)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        var mounts = ParseMountInfo(mountInfo)
            .Where(mount => mount.IsDownloadMount)
            .Select(mount => mount.MountPoint)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (mounts.Any(mount => root == mount || root.StartsWith(mount.TrimEnd('/') + "/", StringComparison.Ordinal)))
            throw new InvalidOperationException("The library directory must not be inside a download mount.");

        var arguments = new List<string> { root };
        // The library's common parent may also contain aliases of download
        // mounts. Never traverse those as if they were imported media.
        // Do not use -xdev: Unraid's actual library bind mounts use fuse.shfs.
        var nested = mounts.Where(mount => mount.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal)).ToArray();
        if (nested.Length > 0)
        {
            arguments.Add("(");
            foreach (var mount in nested)
            {
                if (arguments[^1] != "(") arguments.Add("-o");
                arguments.Add("-path");
                arguments.Add(mount.Replace("\\", "\\\\").Replace("*", "\\*").Replace("?", "\\?").Replace("[", "\\["));
            }
            arguments.AddRange([")", "-prune", "-o"]);
        }
        arguments.AddRange(["(", "-type", "l", "-o", "-name", "*.strm", ")", "-print0"]);
        return arguments;
    }

    private static IEnumerable<ISymlinkOrStrmInfo> GetAllSymlinksAndStrmsWindows(string directoryPath)
    {
        return Directory.EnumerateFileSystemEntries(directoryPath, "*", SearchOption.AllDirectories)
            .Select(x => new FileInfo(x))
            .Select(GetSymlinkOrStrmInfo)
            .Where(x => x != null)
            .Select(x => x!);
    }

    public static ISymlinkOrStrmInfo? GetSymlinkOrStrmInfo(FileInfo x)
    {
        return IsStrm(x) ? new StrmInfo() { StrmPath = x.FullName, TargetUrl = File.ReadAllText(x.FullName).Trim() }
            : IsSymLink(x) ? new SymlinkInfo() { SymlinkPath = x.FullName, TargetPath = x.LinkTarget! }
            : null;
    }

    private static bool IsStrm(FileInfo x) =>
        x.Extension.Equals(".strm", StringComparison.CurrentCultureIgnoreCase);

    private static bool IsSymLink(FileInfo x) =>
        x.Attributes.HasFlag(FileAttributes.ReparsePoint) && x.LinkTarget is not null;

    internal readonly record struct LibraryMount(string MountPoint, string FsType, string? Source)
    {
        // InfiniDysk reports plain FUSE on Unraid. Other FUSE filesystems,
        // including the library itself, must remain visible to the scanner.
        public bool IsDownloadMount => FsType is "fuse.rclone" or "fuse.infinidysk" ||
            (FsType == "fuse" && string.Equals(Source, "infinidysk", StringComparison.OrdinalIgnoreCase));
    }

    internal static IReadOnlyList<LibraryMount> ParseMountInfo(string mountInfo)
    {
        var mounts = new List<LibraryMount>();
        foreach (var line in mountInfo.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(" - ", 2);
            if (parts.Length != 2) continue;
            var fields = parts[0].Split(' ');
            if (fields.Length < 5) continue;
            var mountPoint = System.Text.RegularExpressions.Regex.Replace(fields[4], @"\\([0-7]{3})",
                match => ((char)Convert.ToInt32(match.Groups[1].Value, 8)).ToString());
            var filesystem = parts[1].Split(' ', 3);
            mounts.Add(new LibraryMount(mountPoint, filesystem[0], filesystem.ElementAtOrDefault(1)));
        }
        return mounts;
    }

    public interface ISymlinkOrStrmInfo;

    public struct SymlinkInfo : ISymlinkOrStrmInfo
    {
        public required string SymlinkPath;
        public required string TargetPath;
    }

    public struct StrmInfo : ISymlinkOrStrmInfo
    {
        public required string StrmPath;
        public required string TargetUrl;
    }
}
