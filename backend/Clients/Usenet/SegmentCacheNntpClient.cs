using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Config;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using Serilog;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Clients.Usenet;

public sealed class SegmentCacheNntpClient : WrappingNntpClient
{
    private const string OwnershipFileName = ".nzbdav-segment-cache";
    private const string OwnershipFileContent = "nzbdav decoded segment cache v1\n";
    private readonly string _dir;
    private readonly long _maxBytes;
    private readonly Func<string, bool> _deleteFile;
    private readonly SegmentCacheDirectoryLease _directoryLease;
    private readonly ConcurrentDictionary<string, CacheEntry> _index = new();
    private readonly object _evictLock = new();
    private long _currentBytes;

    private static readonly JsonSerializerOptions HeaderJsonOptions = new() { IncludeFields = true };

    public SegmentCacheNntpClient(INntpClient inner, string cacheDir, long maxBytes)
        : this(inner, cacheDir, maxBytes, TryDelete)
    {
    }

    internal SegmentCacheNntpClient(INntpClient inner, string cacheDir, long maxBytes,
        Func<string, bool> deleteFile, Action<string>? beforeCacheFileValidation = null) : base(inner)
    {
        _dir = Path.GetFullPath(cacheDir);
        _maxBytes = maxBytes;
        _deleteFile = deleteFile;
        Directory.CreateDirectory(_dir);
        ValidateCacheDirectory(beforeCacheFileValidation);
        _directoryLease = SegmentCacheDirectoryLease.Acquire(_dir);
        try
        {
            LoadIndex();
        }
        catch
        {
            _directoryLease.Dispose();
            throw;
        }
    }

    public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken ct)
    {
        return DecodedBodyAsync(segmentId, onConnectionReadyAgain: null, ct);
    }

    public override async Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
        SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved);
        ct.ThrowIfCancellationRequested();
        if (MultiProviderNntpClient.AttributionContext.Value != null)
            return await base.DecodedBodyAsync(segmentId, onConnectionReadyAgain, ct).ConfigureAwait(false);

        string id = segmentId;
        if (TryServeFromCache(id, out var cached))
        {
            PlaybackDiagnosticContext.Current?.RecordCacheHit();
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
            return cached!;
        }
        PlaybackDiagnosticContext.Current?.RecordCacheMiss();

        var response = await base.DecodedBodyAsync(segmentId, onConnectionReadyAgain, ct).ConfigureAwait(false);
        return await WrapForCachingAsync(id, response, ct).ConfigureAwait(false);
    }

    public override async Task<UsenetExclusiveConnection> AcquireExclusiveConnectionAsync(
        string segmentId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (MultiProviderNntpClient.AttributionContext.Value == null && MayServeFromCache(segmentId))
            return new UsenetExclusiveConnection(onConnectionReadyAgain: null);
        return await base.AcquireExclusiveConnectionAsync(segmentId, ct).ConfigureAwait(false);
    }

    public override async Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
        SegmentId segmentId, UsenetExclusiveConnection exclusiveConnection, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            exclusiveConnection.OnConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved);
        ct.ThrowIfCancellationRequested();
        if (MultiProviderNntpClient.AttributionContext.Value != null)
            return await base.DecodedBodyAsync(segmentId, exclusiveConnection, ct).ConfigureAwait(false);

        string id = segmentId;
        if (TryServeFromCache(id, out var cached))
        {
            PlaybackDiagnosticContext.Current?.RecordCacheHit();
            exclusiveConnection.OnConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
            return cached!;
        }
        PlaybackDiagnosticContext.Current?.RecordCacheMiss();

        var response = await base.DecodedBodyAsync(segmentId, exclusiveConnection, ct).ConfigureAwait(false);
        return await WrapForCachingAsync(id, response, ct).ConfigureAwait(false);
    }

    public override async IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
        IReadOnlyList<string> segmentIds, int depth, [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (MultiProviderNntpClient.AttributionContext.Value != null)
        {
            await foreach (var result in base.DecodedBodiesPipelinedAsync(segmentIds, depth, ct)
                               .WithCancellation(ct).ConfigureAwait(false))
                yield return result;
            yield break;
        }

        for (var offset = 0; offset < segmentIds.Count;)
        {
            ct.ThrowIfCancellationRequested();
            var id = segmentIds[offset];
            if (TryServeFromCache(id, out var cached))
            {
                PlaybackDiagnosticContext.Current?.RecordCacheHit();
                offset++;
                // Ownership passes to the consumer, just as with an upstream
                // pipeline response. Its reads may outlive the next MoveNext.
                yield return new PipelinedBodyResult { SegmentId = id, Found = true, Stream = cached!.Stream };
                continue;
            }

            // Keep consecutive misses together so NNTP pipelining still has a
            // useful batch. Do not open later cache hits before they are needed.
            var missing = new List<string> { id };
            for (var next = offset + 1;
                 next < segmentIds.Count && missing.Count < UsenetProviderConfig.MaximumPipeliningDepth
                                         && !MayServeFromCache(segmentIds[next]); next++)
                missing.Add(segmentIds[next]);

            var received = 0;
            await foreach (var result in base.DecodedBodiesPipelinedAsync(missing, depth, ct)
                               .WithCancellation(ct).ConfigureAwait(false))
            {
                YencStream? stream = result.Stream;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (received >= missing.Count || result.SegmentId != missing[received])
                        throw new InvalidDataException("Pipelined segment cache received an unexpected article response.");
                    PlaybackDiagnosticContext.Current?.RecordCacheMiss();
                    if (result.Found && stream != null)
                        stream = await WrapStreamForCachingAsync(result.SegmentId, stream, ct).ConfigureAwait(false);
                }
                catch
                {
                    if (stream != null) await stream.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                received++;
                offset++;
                yield return result with { Stream = stream };
            }

            if (received != missing.Count)
                throw new EndOfStreamException("Pipelined segment cache did not receive every requested article.");
        }
    }

    private bool MayServeFromCache(string id) =>
        _index.TryGetValue(Hash(id), out var entry) && !entry.Invalid;

    private async Task<UsenetDecodedBodyResponse> WrapForCachingAsync(
        string id, UsenetDecodedBodyResponse response, CancellationToken ct)
    {
        if (response.ResponseType != UsenetResponseType.ArticleRetrievedBodyFollows)
            return response;

        try
        {
            return response with
            {
                Stream = await WrapStreamForCachingAsync(id, response.Stream, ct).ConfigureAwait(false)
            };
        }
        catch
        {
            await response.Stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<YencStream> WrapStreamForCachingAsync(string id, YencStream stream, CancellationToken ct)
    {
        UsenetYencHeader? header;
        try
        {
            header = await stream.GetYencHeadersAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (!ct.IsCancellationRequested &&
                                  e is not UsenetSharp.Exceptions.ReadInactivityTimeoutException
                                      and not NzbWebDAV.Exceptions.BodyProgressStalledException
                                      and not UsenetSharp.Exceptions.UsenetException
                                      and not UsenetSharp.Exceptions.YencPartTooShortException
                                      and not IOException
                                      and not TimeoutException)
        {
            header = null;
        }

        ct.ThrowIfCancellationRequested();
        if (header == null) return stream;
        return new WriteThroughStream(stream, header, BlobPath(Hash(id)), _dir, PublishCacheEntry);
    }

    private bool TryServeFromCache(string id, out UsenetDecodedBodyResponse? response)
    {
        response = null;
        var hash = Hash(id);
        if (!_index.TryGetValue(hash, out var entry) || entry.Invalid) return false;

        var blobPath = BlobPath(hash);
        try
        {
            RequireRegularDirectory(_dir);
            RequireRegularDirectory(Path.GetDirectoryName(blobPath)!);
            RequireRegularFile(blobPath);
            RequireRegularFile(blobPath + ".h");
            var header = JsonSerializer.Deserialize<UsenetYencHeader>(
                File.ReadAllText(blobPath + ".h"), HeaderJsonOptions);
            if (header == null || header.PartSize != entry.Size || new FileInfo(blobPath).Length != entry.Size)
            {
                Drop(hash, entry);
                return false;
            }

            var fileStream = new FileStream(blobPath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, bufferSize: 81920, useAsync: true);
            entry.LastAccessTicks = DateTime.UtcNow.Ticks;
            response = new UsenetDecodedBodyResponse
            {
                SegmentId = id,
                ResponseCode = (int)UsenetResponseType.ArticleRetrievedBodyFollows,
                ResponseMessage = "222 - Article retrieved from segment cache",
                Stream = new CachedYencStream(header, fileStream),
            };
            return true;
        }
        catch
        {
            Drop(hash, entry);
            return false;
        }
    }

    private void PublishCacheEntry(string hash, string tempPath, string blobPath, long size)
    {
        lock (_evictLock)
        {
            RequireRegularDirectory(Path.GetDirectoryName(Path.GetDirectoryName(blobPath))!);
            RequireRegularDirectory(Path.GetDirectoryName(blobPath)!);
            File.Move(tempPath, blobPath, overwrite: true);
            File.Move(tempPath + ".h.tmp", blobPath + ".h", overwrite: true);
            if (_index.TryGetValue(hash, out var existing)) _currentBytes -= existing.Size;
            _index[hash] = new CacheEntry { Size = size, LastAccessTicks = DateTime.UtcNow.Ticks };
            _currentBytes += size;
        }

        EvictIfNeeded();
    }

    private void Drop(string hash, CacheEntry expectedEntry)
    {
        lock (_evictLock)
        {
            if (!_index.TryGetValue(hash, out var entry) || !ReferenceEquals(entry, expectedEntry)) return;
            entry.Invalid = true;
            DeleteEntry(hash, entry);
        }
    }

    private void DeleteEntry(string hash, CacheEntry entry)
    {
        // Failed deletions still occupy disk. Retain their accounted bytes so
        // later eviction attempts can retry, rather than silently losing them.
        var blob = BlobPath(hash);
        try
        {
            RequireRegularDirectory(_dir);
            RequireRegularDirectory(Path.GetDirectoryName(blob)!);
        }
        catch (IOException)
        {
            return;
        }
        if (!_deleteFile(blob)) return;
        _deleteFile(blob + ".h");
        if (_index.TryRemove(hash, out _)) _currentBytes -= entry.Size;
    }

    private void EvictIfNeeded()
    {
        if (_currentBytes <= _maxBytes) return;
        lock (_evictLock)
        {
            if (_currentBytes <= _maxBytes) return;
            foreach (var kv in _index.OrderBy(x => x.Value.LastAccessTicks).ToList())
            {
                if (_currentBytes <= _maxBytes) break;
                DeleteEntry(kv.Key, kv.Value);
            }
        }
    }

    private void LoadIndex()
    {
        try
        {
            foreach (var shard in Directory.EnumerateDirectories(_dir))
            foreach (var file in Directory.EnumerateFiles(shard))
            {
                RequireRegularDirectory(_dir);
                RequireRegularDirectory(shard);
                var shardName = Path.GetFileName(shard);
                var fileName = Path.GetFileName(file);
                if (shardName.Length != 2 || !IsUpperHex(shardName)
                    || !IsOwnedCacheFileName(fileName, shardName)) continue;
                if (!TryRequireExistingRegularFile(file)) continue;
                // The layout was validated and this process holds the directory
                // lease. Only reap owned temporaries without a live writer;
                // draining client generations keep their registrations alive.
                if (fileName.EndsWith(".tmp", StringComparison.Ordinal))
                {
                    SegmentCacheDirectoryLease.DeleteAbandoned(file, SafeDelete);
                    continue;
                }
                if (!IsHash(fileName)) continue;
                var info = new FileInfo(file);
                if (!info.Exists) continue;
                _index[Path.GetFileName(file)] = new CacheEntry
                {
                    Size = info.Length,
                    LastAccessTicks = info.LastWriteTimeUtc.Ticks,
                };
                _currentBytes += info.Length;
            }
        }
        catch (Exception e)
        {
            Log.Warning(e, "Segment cache: failed to scan {Dir}; starting empty.", _dir);
        }

        EvictIfNeeded();
    }

    private void ValidateCacheDirectory(Action<string>? beforeFileValidation)
    {
        RequireRegularDirectory(_dir);
        var marker = Path.Combine(_dir, OwnershipFileName);
        var hasMarker = File.Exists(marker);
        if (hasMarker)
        {
            RequireRegularFile(marker);
            if (File.ReadAllText(marker) != OwnershipFileContent)
                throw new IOException("The segment cache directory has an unrecognized ownership marker.");
        }

        // Validate the entire shallow layout before writing a marker or doing
        // eviction. This also accepts the previous hash/shard cache format,
        // while refusing shared directories and symbolic links without changes.
        foreach (var entry in Directory.EnumerateFileSystemEntries(_dir))
        {
            if (Path.GetFileName(entry) == OwnershipFileName && hasMarker) continue;
            if (Path.GetFileName(entry) == SegmentCacheDirectoryLease.LockFileName && hasMarker)
            {
                RequireRegularFile(entry);
                continue;
            }
            var shard = Path.GetFileName(entry);
            if (shard.Length != 2 || !IsUpperHex(shard))
                throw new IOException("Use a dedicated empty directory or an existing NzbDAV segment cache.");
            RequireRegularDirectory(entry);
            var files = Directory.GetFileSystemEntries(entry).ToHashSet(StringComparer.Ordinal);
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                if (!IsOwnedCacheFileName(name, shard))
                    throw new IOException("The segment cache directory contains files that are not cache entries.");
                beforeFileValidation?.Invoke(file);
                // An existing writer can publish or cancel after enumeration.
                // Missing owned files are harmless; unexpected names and links
                // still reject the directory before any cleanup is attempted.
                if (!TryRequireExistingRegularFile(file)) continue;
                if (!hasMarker && (IsHash(name) || name.EndsWith(".h", StringComparison.Ordinal)))
                {
                    var blob = Path.Combine(entry, name[..64]);
                    if (!files.Contains(blob) || !files.Contains(blob + ".h"))
                        throw new IOException("The existing directory does not contain a valid legacy segment cache.");
                    try
                    {
                        RequireRegularFile(blob);
                        RequireRegularFile(blob + ".h");
                        var header = JsonSerializer.Deserialize<UsenetYencHeader>(
                            File.ReadAllText(blob + ".h"), HeaderJsonOptions);
                        if (header == null || header.PartSize <= 0 || header.PartSize != new FileInfo(blob).Length)
                            throw new IOException("The existing directory does not contain a valid legacy segment cache.");
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                }
            }
        }

        if (!hasMarker)
        {
            using var writer = new StreamWriter(new FileStream(marker, FileMode.CreateNew, FileAccess.Write));
            writer.Write(OwnershipFileContent);
        }
    }

    private static bool IsOwnedCacheFileName(string name, string shard)
    {
        if (name.Length < 64 || !name.StartsWith(shard, StringComparison.Ordinal) || !IsHash(name[..64]))
            return false;
        var suffix = name[64..];
        if (suffix is "" or ".h") return true;
        // WriteThroughStream creates HASH.GUID.tmp and HASH.GUID.tmp.h.tmp.
        return suffix.Length >= 33 && suffix[0] == '.'
            && Guid.TryParseExact(suffix.AsSpan(1, 32), "N", out _)
            && suffix[33..] is ".tmp" or ".tmp.h.tmp";
    }

    private static bool IsHash(string name) => name.Length == 64 && IsUpperHex(name);

    private static bool IsUpperHex(string value) =>
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static void RequireRegularDirectory(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Segment cache directories must be regular directories, not symbolic links.");
    }

    private static void RequireRegularFile(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Segment cache entries must be regular files, not directories or symbolic links.");
    }

    private static bool TryRequireExistingRegularFile(string path)
    {
        try
        {
            RequireRegularFile(path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private string BlobPath(string hash) => Path.Combine(_dir, hash[..2], hash);

    private static string Hash(string id)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    private static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return !Directory.Exists(path);
            RequireRegularDirectory(Path.GetDirectoryName(path)!);
            RequireRegularDirectory(Path.GetDirectoryName(Path.GetDirectoryName(path))!);
            RequireRegularFile(path);
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void SafeDelete(string path) => TryDelete(path);

    public override void Dispose()
    {
        try
        {
            base.Dispose();
        }
        finally
        {
            _directoryLease.Dispose();
        }
    }

    private sealed class CacheEntry
    {
        public long Size;
        public long LastAccessTicks;
        public volatile bool Invalid;
    }

    private sealed class WriteThroughStream : YencStream
    {
        private readonly YencStream _source;
        private readonly UsenetYencHeader _header;
        private readonly string _blobPath;
        private readonly string _tempPath;
        private readonly Action<string, string, string, long> _publishEntry;
        private readonly IDisposable _writerLease;
        private FileStream? _temp;
        private long _written;
        private bool _eof;
        private bool _writeFailed;
        private int _disposed;

        public WriteThroughStream(YencStream source, UsenetYencHeader header, string blobPath, string directory,
            Action<string, string, string, long> publishEntry) : base(Null)
        {
            _source = source;
            _header = header;
            _blobPath = blobPath;
            _tempPath = blobPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            _publishEntry = publishEntry;
            _writerLease = SegmentCacheDirectoryLease.BeginWriter(directory, _tempPath);
        }

        public override ValueTask<UsenetYencHeader?> GetYencHeadersAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<UsenetYencHeader?>(_header);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            // An empty probe cannot certify that the source reached its real EOF.
            if (buffer.IsEmpty) return 0;
            var n = await _source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (n > 0)
            {
                if (!_writeFailed)
                {
                    try
                    {
                        _temp ??= OpenTemp();
                        await _temp.WriteAsync(buffer[..n], cancellationToken).ConfigureAwait(false);
                        _written += n;
                    }
                    catch
                    {
                        _writeFailed = true;
                    }
                }
            }
            else
            {
                _eof = true;
            }

            return n;
        }

        private FileStream OpenTemp()
        {
            RequireRegularDirectory(Path.GetDirectoryName(Path.GetDirectoryName(_blobPath))!);
            Directory.CreateDirectory(Path.GetDirectoryName(_blobPath)!);
            RequireRegularDirectory(Path.GetDirectoryName(_blobPath)!);
            return new FileStream(_tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 81920, useAsync: true);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    _source.Dispose();
                }
                catch
                {
                    _writeFailed = true;
                    throw;
                }
                finally
                {
                    try
                    {
                        FinalizeCacheEntry();
                    }
                    finally
                    {
                        _writerLease.Dispose();
                    }
                }
            }

            base.Dispose(disposing);
        }

        private void FinalizeCacheEntry()
        {
            try
            {
                _temp?.Dispose();
            }
            catch
            {
                _writeFailed = true;
            }

            try
            {
                if (_eof && !_writeFailed && _temp != null && _written == _header.PartSize)
                {
                    RequireRegularDirectory(Path.GetDirectoryName(Path.GetDirectoryName(_blobPath))!);
                    RequireRegularDirectory(Path.GetDirectoryName(_blobPath)!);
                    // Readers may already be serving this same article.
                    // Publish a complete sidecar atomically instead of
                    // exposing truncated JSON while a second writer saves it.
                    File.WriteAllText(_tempPath + ".h.tmp", JsonSerializer.Serialize(_header, HeaderJsonOptions));
                    _publishEntry(Path.GetFileName(_blobPath), _tempPath, _blobPath, _written);
                }
                else
                {
                    SafeDelete(_tempPath);
                }
            }
            catch
            {
                SafeDelete(_tempPath);
                // A competing writer may have published a valid entry.
                // Failure owns only this writer's temporary files.
                SafeDelete(_tempPath + ".h.tmp");
            }
        }
    }
}
