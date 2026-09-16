namespace NzbWebDAV.Clients.Usenet;

/// <summary>
/// Client generations and their outstanding writers share one process lease.
/// Other processes cannot use the same cache concurrently, so abandoned files
/// can be removed after a crash without deleting another process's live work.
/// </summary>
internal sealed class SegmentCacheDirectoryLease : IDisposable
{
    internal const string LockFileName = ".nzbdav-segment-cache.lock";
    private static readonly object Sync = new();
    private static readonly Dictionary<string, SharedLease> Directories = new(StringComparer.Ordinal);
    private static readonly HashSet<string> ActiveWriters = new(StringComparer.Ordinal);
    private readonly string _directory;
    private bool _disposed;

    private SegmentCacheDirectoryLease(string directory) => _directory = directory;

    public static SegmentCacheDirectoryLease Acquire(string directory)
    {
        lock (Sync)
        {
            if (Directories.TryGetValue(directory, out var current))
                current.References++;
            else
            {
                var processLock = new FileStream(Path.Combine(directory, LockFileName),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                Directories.Add(directory, new SharedLease(processLock));
            }
            return new SegmentCacheDirectoryLease(directory);
        }
    }

    public static IDisposable BeginWriter(string directory, string temporaryPath)
    {
        lock (Sync)
        {
            var lease = Acquire(directory);
            ActiveWriters.Add(temporaryPath);
            ActiveWriters.Add(temporaryPath + ".h.tmp");
            return new WriterLease(lease, temporaryPath);
        }
    }

    public static void DeleteAbandoned(string path, Action<string> delete)
    {
        lock (Sync)
        {
            if (!ActiveWriters.Contains(path)) delete(path);
        }
    }

    public void Dispose()
    {
        lock (Sync)
        {
            if (_disposed) return;
            _disposed = true;
            var shared = Directories[_directory];
            if (--shared.References != 0) return;
            shared.ProcessLock.Dispose();
            Directories.Remove(_directory);
        }
    }

    private sealed class SharedLease(FileStream processLock)
    {
        public FileStream ProcessLock { get; } = processLock;
        public int References = 1;
    }

    private sealed class WriterLease(SegmentCacheDirectoryLease directoryLease, string temporaryPath) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            lock (Sync)
            {
                if (_disposed) return;
                _disposed = true;
                ActiveWriters.Remove(temporaryPath);
                ActiveWriters.Remove(temporaryPath + ".h.tmp");
                directoryLease.Dispose();
            }
        }
    }
}
