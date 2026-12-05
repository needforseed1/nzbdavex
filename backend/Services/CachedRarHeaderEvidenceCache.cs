using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Models;
using NzbWebDAV.Queue.FileProcessors;

namespace NzbWebDAV.Services;

// Only validated numeric ranges survive speculation, never headers or derived
// keys. Process-local keyed identities bind them to their exact archive inputs.
internal sealed class CachedRarHeaderEvidenceCache : IDisposable
{
    internal static readonly CachedRarHeaderEvidenceCache Shared = new();
    private readonly byte[] _identityKey = RandomNumberGenerator.GetBytes(32);
    private readonly MemoryCache _cache;
    private readonly TimeSpan _lifetime;

    internal CachedRarHeaderEvidenceCache(int capacity = 8192, TimeSpan? lifetime = null)
    {
        _cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = capacity });
        _lifetime = lifetime ?? TimeSpan.FromMinutes(2);
    }

    internal Scope? ForArchive(LazyRarProcessor.Result source) => ForArchive(new DavMultipartFile.Meta
    {
        AesParams = source.AesParams,
        ArchivePassword = source.Password,
        PathInArchive = source.PathInArchive,
        FileParts = [source.FirstPart],
        PendingParts = source.PendingParts,
    });

    internal Scope? ForArchive(DavMultipartFile.Meta meta)
    {
        if (meta.AesParams is not { DecodedSize: > 0 } aes
            || meta.FileParts is not { Length: > 0 }
            || meta.PendingParts is not { Length: > 0 }) return null;
        using var hash = NewHash();
        Append(hash, meta.PathInArchive);
        Append(hash, meta.ArchivePassword);
        Append(hash, aes.DecodedSize);
        Append(hash, aes.Key);
        Append(hash, aes.Iv);
        Append(hash, meta.FileParts[0].FilePartByteRange.StartInclusive);
        Append(hash, meta.FileParts[0].FilePartByteRange.EndExclusive);
        // Bind to ordered full-archive membership across resolved + pending
        // parts so a partial commit of leading volumes preserves warmup
        // evidence for the remaining volumes at their absolute ordinals.
        Append(hash, meta.FileParts.Length + meta.PendingParts.Length);
        foreach (var part in meta.FileParts)
            Append(hash, part.SegmentIds, part.SegmentIdByteRange);
        foreach (var part in meta.PendingParts)
            Append(hash, part.SegmentIds, part.SegmentIdByteRange);

        var ordinals = new Dictionary<DavMultipartFile.PendingPart, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < meta.PendingParts.Length; i++)
            if (!ordinals.TryAdd(meta.PendingParts[i], meta.FileParts.Length + i)) return null;
        return new Scope(this, hash.GetHashAndReset(), ordinals);
    }

    internal sealed class Scope(CachedRarHeaderEvidenceCache owner, byte[] archiveIdentity,
        Dictionary<DavMultipartFile.PendingPart, int> ordinals)
    {
        internal void Record(DavMultipartFile.PendingPart pending, DavMultipartFile.FilePart validated)
        {
            if (!ordinals.TryGetValue(pending, out var ordinal)) return;
            var range = new PayloadRange(validated.FilePartByteRange.StartInclusive,
                validated.FilePartByteRange.EndExclusive);
            owner._cache.Set(Key(pending, ordinal), range, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = owner._lifetime,
                Size = 1,
            });
        }

        internal bool TryGet(DavMultipartFile.PendingPart pending, out DavMultipartFile.FilePart part)
        {
            part = null!;
            if (!ordinals.TryGetValue(pending, out var ordinal)
                || pending.HeaderPrefix is not { Length: > 0 }
                || !owner._cache.TryGetValue(Key(pending, ordinal), out PayloadRange range)
                || range.Start < 0 || range.End <= range.Start
                || range.End > pending.SegmentIdByteRange.EndExclusive) return false;
            part = new DavMultipartFile.FilePart
            {
                SegmentIds = pending.SegmentIds.ToArray(),
                SegmentIdByteRange = new LongRange(pending.SegmentIdByteRange.StartInclusive,
                    pending.SegmentIdByteRange.EndExclusive),
                FilePartByteRange = new LongRange(range.Start, range.End),
            };
            return true;
        }

        private string Key(DavMultipartFile.PendingPart pending, int ordinal)
        {
            using var hash = owner.NewHash();
            Append(hash, archiveIdentity);
            Append(hash, ordinal);
            Append(hash, pending.SegmentIds, pending.SegmentIdByteRange);
            Append(hash, pending.HeaderPrefix);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
    }

    private readonly record struct PayloadRange(long Start, long End);
    private IncrementalHash NewHash() => IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, _identityKey);
    private static void Append(IncrementalHash hash, long value) => hash.AppendData(BitConverter.GetBytes(value));
    private static void Append(IncrementalHash hash, string? value) =>
        Append(hash, value is null ? null : Encoding.UTF8.GetBytes(value));
    private static void Append(IncrementalHash hash, byte[]? value)
    {
        Append(hash, value?.Length ?? -1);
        if (value is not null) hash.AppendData(value);
    }
    private static void Append(IncrementalHash hash, string[] segments, LongRange range)
    {
        Append(hash, segments.Length);
        foreach (var segment in segments) Append(hash, segment);
        Append(hash, range.StartInclusive);
        Append(hash, range.EndExclusive);
    }

    public void Dispose()
    {
        _cache.Dispose();
        CryptographicOperations.ZeroMemory(_identityKey);
    }
}
