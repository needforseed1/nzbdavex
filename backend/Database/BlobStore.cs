using MemoryPack;
using Microsoft.Extensions.Caching.Memory;
using NzbWebDAV.Database.Models;
using ZstdSharp;

namespace NzbWebDAV.Database;

public class BlobStore
{
    private static readonly int CompressionLevel = 1;
    private static readonly string ConfigPath = DavDatabaseContext.ConfigPath;
    private static readonly AsyncLocal<string?> ConfigPathOverride = new();
    private static readonly Lock LockObj = new();
    private static readonly MemoryCache MetadataCache = new(new MemoryCacheOptions
    {
        SizeLimit = 16,
    });
    private static readonly TimeSpan MetadataCacheSlidingExpiration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MetadataCacheAbsoluteExpiration = TimeSpan.FromMinutes(10);

    internal static IDisposable UseConfigPathOverride(string configPath)
    {
        var previous = ConfigPathOverride.Value;
        ConfigPathOverride.Value = configPath;
        return new ConfigPathOverrideScope(previous);
    }

    private sealed class ConfigPathOverrideScope(string? previous) : IDisposable
    {
        public void Dispose() => ConfigPathOverride.Value = previous;
    }

    private static string GetBlobPath(Guid id)
    {
        var guidStr = id.ToString("N"); // Without hyphens
        var firstTwo = guidStr[..2];
        var nextTwo = guidStr.Substring(2, 2);
        var fileName = id.ToString(); // With hyphens for readability

        return Path.Combine(ConfigPathOverride.Value ?? ConfigPath, "blobs", firstTwo, nextTwo, fileName);
    }

    private static FileStream OpenTemporaryBlobWrite(string blobPath, out string temporaryPath)
    {
        var directory = Path.GetDirectoryName(blobPath);
        temporaryPath = $"{blobPath}.{Guid.NewGuid():N}.tmp";

        // Acquire the temporary handle inside the lock so cleanup cannot
        // remove the directory between CreateDirectory and opening the file.
        FileStream fileStream;
        lock (LockObj)
        {
            Directory.CreateDirectory(directory!);
            fileStream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }

        return fileStream;
    }

    public static async Task WriteBlob(Guid id, Stream stream)
    {
        await WriteBlobFile(GetBlobPath(id), stream);
        InvalidateMetadataCache(id);
    }

    internal static async Task WriteBlobFile(string blobPath, Stream stream)
    {
        await WriteBlobFile(blobPath, fileStream => stream.CopyToAsync(fileStream));
    }

    public static async Task WriteBlob<T>(Guid id, T blob)
    {
        await WriteBlobFile(
            GetBlobPath(id),
            async fileStream =>
            {
                await using var compressionStream = new CompressionStream(
                    fileStream,
                    CompressionLevel,
                    leaveOpen: true);
                await MemoryPackSerializer.SerializeAsync(compressionStream, blob);
            },
            onMovedLocked: () => UpdateMetadataCacheLocked(id, blob));
    }

    /// <summary>
    /// Updates an existing blob atomically without resurrecting a blob that has
    /// been deleted concurrently (e.g., during lazy RAR resolution persistence).
    /// </summary>
    public static async Task<bool> WriteBlobIfExists<T>(Guid id, T blob)
    {
        var blobPath = GetBlobPath(id);
        if (!File.Exists(blobPath)) return false;

        var fileStream = OpenTemporaryBlobWrite(blobPath, out var temporaryPath);
        try
        {
            await using (fileStream.ConfigureAwait(false))
            {
                await using var compressionStream = new CompressionStream(
                    fileStream,
                    CompressionLevel,
                    leaveOpen: true);
                await MemoryPackSerializer.SerializeAsync(compressionStream, blob).ConfigureAwait(false);
                await fileStream.FlushAsync().ConfigureAwait(false);
            }

            lock (LockObj)
            {
                if (!File.Exists(blobPath)) return false;
                File.Move(temporaryPath, blobPath, overwrite: true);
                UpdateMetadataCacheLocked(id, blob);
                return true;
            }
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static async Task WriteBlobFile(string blobPath, Func<Stream, Task> writeAsync, Action? onMovedLocked = null)
    {
        var fileStream = OpenTemporaryBlobWrite(blobPath, out var temporaryPath);
        try
        {
            await using (fileStream.ConfigureAwait(false))
            {
                await writeAsync(fileStream).ConfigureAwait(false);
                await fileStream.FlushAsync().ConfigureAwait(false);
            }

            // The temporary file lives beside the destination, so this rename
            // is atomic. Readers retain the previous complete blob until the
            // replacement is fully written and closed, then new readers see
            // the complete replacement without an exclusive-writer window.
            lock (LockObj)
            {
                File.Move(temporaryPath, blobPath, overwrite: true);
                onMovedLocked?.Invoke();
            }
        }
        finally
        {
            // Serialization/copy failures must leave the prior blob intact and
            // must not accumulate abandoned temporary files.
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    public static bool Exists(Guid id) => File.Exists(GetBlobPath(id));

    public static Stream? ReadBlob(Guid id)
    {
        var blobPath = GetBlobPath(id);
        return File.Exists(blobPath) ? File.OpenRead(blobPath) : null;
    }

    public static async Task<T?> ReadBlob<T>(Guid id)
    {
        if (MetadataCache.TryGetValue(id, out var cached) && cached is T typedCached)
            return typedCached;

        var stream = ReadBlob(id);
        if (stream == null) return default;
        T? value;
        await using (var fileStream = stream)
        await using (var decompressionStream = new DecompressionStream(fileStream))
        {
            value = await MemoryPackSerializer.DeserializeAsync<T>(decompressionStream);
        }

        if (value is not null && IsCacheableMetadata(value))
        {
            lock (LockObj)
            {
                // Avoid caching an entry that was deleted while we were reading.
                if (File.Exists(GetBlobPath(id)))
                {
                    MetadataCache.Set(id, value, new MemoryCacheEntryOptions
                    {
                        SlidingExpiration = MetadataCacheSlidingExpiration,
                        AbsoluteExpirationRelativeToNow = MetadataCacheAbsoluteExpiration,
                        Size = 1,
                    });
                }
            }
        }

        return value;
    }

    private static bool IsCacheableMetadata<T>(T value) => value switch
    {
        DavNzbFile => true,
        DavRarFile => true,
        // Never cache unresolved lazy DavMultipartFile instances: LazyRarResolver
        // mutates Metadata in-memory and compares against on-disk blobs when persisting.
        DavMultipartFile mpf => !mpf.Metadata.IsLazy,
        _ => false,
    };

    private static void UpdateMetadataCacheLocked<T>(Guid id, T blob)
    {
        if (blob is not null && IsCacheableMetadata(blob))
        {
            MetadataCache.Set(id, blob, new MemoryCacheEntryOptions
            {
                SlidingExpiration = MetadataCacheSlidingExpiration,
                AbsoluteExpirationRelativeToNow = MetadataCacheAbsoluteExpiration,
                Size = 1,
            });
        }
        else
        {
            MetadataCache.Remove(id);
        }
    }

    private static void InvalidateMetadataCache(Guid id)
    {
        lock (LockObj)
        {
            MetadataCache.Remove(id);
        }
    }

    public static void Delete(Guid id)
    {
        var blobPath = GetBlobPath(id);

        lock (LockObj)
        {
            MetadataCache.Remove(id);
            // Delete the file under LockObj so WriteBlobIfExists cannot race
            // between its File.Exists check and File.Move to resurrect it.
            if (File.Exists(blobPath))
            {
                File.Delete(blobPath);
            }

            // Clean up empty directories
            // Structure: CONFIG_PATH/blobs/{firstTwo}/{nextTwo}/{fileName}
            var nextTwoDir = Path.GetDirectoryName(blobPath);
            var firstTwoDir = Path.GetDirectoryName(nextTwoDir);

            TryDeleteEmptyDirectory(nextTwoDir);
            TryDeleteEmptyDirectory(firstTwoDir);
        }
    }

    private static void TryDeleteEmptyDirectory(string? directory)
    {
        if (string.IsNullOrEmpty(directory)) return;
        if (!Directory.Exists(directory)) return;
        if (!IsDirectoryEmpty(directory)) return;
        Directory.Delete(directory, recursive: false);
    }

    private static bool IsDirectoryEmpty(string path)
    {
        return !Directory.EnumerateFileSystemEntries(path).Any();
    }
}
