using System.Security.Cryptography;
using System.Text;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Streams;
using NzbWebDAV.Utils;
using SharpCompress.Common.Rar;
using SharpCompress.Common.Rar.Headers;

namespace NzbWebDAV.Services;

// Deliberately accepts only already downloaded bytes and metadata. This helper
// cannot repair bounds, fetch articles, resolve live files, or publish a blob.
internal static class CachedRarHeaderParser
{
    internal const int MaximumPrefixLength = 16 * 1024;

    internal enum SkipReason
    {
        None, InvalidFirstPart, MissingPrefix, OversizedPrefix, InvalidBounds,
        MissingMember, InsufficientOrInvalidHeader, UnsupportedHeader,
        InconsistentEncryption, InvalidSplit, InvalidTotal,
    }

    internal sealed record Outcome(
        DavMultipartFile.FilePart[]? FileParts, SkipReason Reason, int PrefixesAttempted);

    // Captured from the authoritative first probe. No keys are derived here:
    // matching continuation parameters proves that the existing AES stream's
    // single key/IV representation remains appropriate for the entire map.
    internal sealed record HeaderFingerprint(
        bool IsRar5, bool IsEncrypted, bool IsSplitBefore, bool IsSplitAfter,
        long UncompressedSize, string CryptoParameters)
    {
        // Do not persist salt, IV and password-check material a second time.
        internal string Identity => (IsRar5 ? "rar5" : "rar4") +
            (IsEncrypted ? ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CryptoParameters))) : "");
    }

    internal static HeaderFingerprint CaptureFingerprint(IRarHeader header)
    {
        var crypto = header.GetRar5CryptoInfo();
        var salt = header.GetR4Salt();
        string parameters;
        if (crypto is not null)
        {
            parameters = string.Join(':',
                crypto.GetReflectionField("LG2Count"),
                crypto.GetReflectionField("UsePswCheck"),
                Convert.ToHexString((byte[])crypto.GetReflectionField("Salt")!),
                Convert.ToHexString((byte[])crypto.GetReflectionField("InitV")!),
                Convert.ToHexString((byte[])crypto.GetReflectionField("PswCheck")!));
        }
        else parameters = salt is null ? "" : Convert.ToHexString(salt);
        return new HeaderFingerprint(
            (bool)header.GetReflectionProperty("IsRar5")!, header.GetIsEncrypted(),
            (bool)header.GetReflectionProperty("IsSplitBefore")!, header.GetIsSplitAfter(),
            header.GetUncompressedSize(), parameters);
    }

    internal static async Task<Outcome> BuildCompleteMapAsync(
        LazyRarProcessor.Result source, CancellationToken ct,
        CachedRarHeaderEvidenceCache? evidenceCache = null,
        IProgress<int>? validatedProgress = null)
    {
        ct.ThrowIfCancellationRequested();
        var attempted = 0;
        Outcome Decline(SkipReason reason) => new(null, reason, attempted);
        if (!ValidPart(source.FirstPart) || source.TotalFileSize <= 0 ||
            string.IsNullOrEmpty(source.PathInArchive))
            return Decline(SkipReason.InvalidFirstPart);

        var first = source.FirstHeaderFingerprint;
        if (first is null) return Decline(SkipReason.InvalidFirstPart);
        var encrypted = source.AesParams is not null;
        if (encrypted && (first is null || !first.IsEncrypted ||
                          source.AesParams!.DecodedSize != source.TotalFileSize ||
                          source.AesParams.Iv.Length != 16 ||
                          source.AesParams.Key.Length != (first.IsRar5 ? 32 : 16)))
            return Decline(SkipReason.InconsistentEncryption);
        if (first is not null && (first.IsEncrypted != encrypted ||
                                 first.UncompressedSize != source.TotalFileSize))
            return Decline(SkipReason.InconsistentEncryption);
        if (first is not null && (first.IsSplitBefore ||
                                 first.IsSplitAfter != (source.PendingParts.Length > 0)))
            return Decline(SkipReason.InvalidSplit);

        // Preflight every volume before paying for any header KDF. Copies below
        // are privately owned; no original DTO, range, or segment array changes.
        foreach (var pending in source.PendingParts)
        {
            ct.ThrowIfCancellationRequested();
            if (!ValidSegments(pending.SegmentIds) || !ValidRange(pending.SegmentIdByteRange) ||
                pending.SegmentIdByteRange.StartInclusive != 0)
                return Decline(SkipReason.InvalidBounds);
            if (pending.HeaderPrefix is not { Length: > 0 }) return Decline(SkipReason.MissingPrefix);
            if (pending.HeaderPrefix.Length > MaximumPrefixLength)
                return Decline(SkipReason.OversizedPrefix);
            if (pending.HeaderPrefix.Length > pending.SegmentIdByteRange.EndExclusive)
                return Decline(SkipReason.InvalidBounds);
        }

        using var rar3 = new Rar3DerivedKeyCache();
        // Volume 0 already verified the password; continuation headers are
        // CRC32- and fingerprint-checked, so defer redundant RAR5 PswCheck KDF.
        using var rar5 = new Rar5DerivedKeyCache(deferPswCheck: true);
        var evidence = (evidenceCache ?? CachedRarHeaderEvidenceCache.Shared).ForArchive(source);
        var parts = new DavMultipartFile.FilePart[source.PendingParts.Length + 1];
        parts[0] = CopyPart(source.FirstPart);
        long total = parts[0].FilePartByteRange.Count;
        for (var i = 0; i < source.PendingParts.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var pending = source.PendingParts[i];
            attempted++;
            IRarHeader? header;
            try
            {
                await using var stream = new LongSeekablePrefixStream(pending.HeaderPrefix!);
                header = await RarUtil.FindContinuationHeaderAsync(
                    stream, source.Password, source.PathInArchive, rar3, rar5, ct, expectedVolumeNumber: i + 1).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            catch (InvalidDataException)
            {
                return Decline(SkipReason.InvalidSplit);
            }
            catch (UnsupportedRarCompressionMethodException)
            {
                return Decline(SkipReason.UnsupportedHeader);
            }
            catch (Exception e) when (!e.IsCancellationException() &&
                                      e is IOException or SharpCompress.Common.SharpCompressException or
                                          System.Security.Cryptography.CryptographicException or
                                          ArgumentException or OverflowException)
            {
                return Decline(SkipReason.InsufficientOrInvalidHeader);
            }
            if (header is null) return Decline(SkipReason.MissingMember);
            if (header.GetIsSolid() || header.GetCompressionMethod() != 0)
                return Decline(SkipReason.UnsupportedHeader);
            var fingerprint = CaptureFingerprint(header);
            if (!fingerprint.IsSplitBefore || fingerprint.IsSplitAfter != (i < source.PendingParts.Length - 1))
                return Decline(SkipReason.InvalidSplit);
            if (fingerprint.UncompressedSize != source.TotalFileSize ||
                header.GetCompressedSize() != header.GetAdditionalDataSize())
                return Decline(SkipReason.InvalidTotal);
            if (fingerprint.IsEncrypted != encrypted ||
                (first is not null && (fingerprint.IsRar5 != first.IsRar5 ||
                                      fingerprint.CryptoParameters != first.CryptoParameters)))
                return Decline(SkipReason.InconsistentEncryption);
            try
            {
                var start = header.GetDataStartPosition();
                var size = header.GetAdditionalDataSize();
                var end = checked(start + size);
                if (start < 0 || size <= 0 || start > pending.HeaderPrefix!.Length ||
                    end > pending.SegmentIdByteRange.EndExclusive)
                    return Decline(SkipReason.InvalidBounds);
                parts[i + 1] = new DavMultipartFile.FilePart
                {
                    SegmentIds = pending.SegmentIds.ToArray(),
                    SegmentIdByteRange = CopyRange(pending.SegmentIdByteRange),
                    FilePartByteRange = new LongRange(start, end),
                };
                total = checked(total + size);
                // Preserve this fully checked volume even if health finishes
                // before the next header. This is not a complete-map verdict.
                evidence?.Record(pending, parts[i + 1]);
                validatedProgress?.Report(i + 1);
            }
            catch (OverflowException) { return Decline(SkipReason.InvalidBounds); }
        }
        ct.ThrowIfCancellationRequested();
        try
        {
            // RAR stored AES is one CBC ciphertext stream. Volume splits may
            // occur within a block; only its complete packed sum must align.
            var expected = RarVolumeBounds.ExpectedPackedSize(source.TotalFileSize, encrypted);
            if (total != expected || (encrypted && total % 16 != 0))
                return Decline(SkipReason.InvalidTotal);
        }
        catch (InvalidDataException) { return Decline(SkipReason.InvalidTotal); }
        return new Outcome(parts, SkipReason.None, attempted);
    }

    private static bool ValidSegments(string[]? ids) =>
        ids is { Length: > 0 } && ids.All(id => !string.IsNullOrEmpty(id));

    private static bool ValidRange(LongRange? range) =>
        range is not null && range.StartInclusive >= 0 && range.EndExclusive > range.StartInclusive;

    private static bool ValidPart(DavMultipartFile.FilePart? part) =>
        part is not null && ValidSegments(part.SegmentIds) &&
        ValidRange(part.SegmentIdByteRange) && ValidRange(part.FilePartByteRange) &&
        part.SegmentIdByteRange.Contains(part.FilePartByteRange);

    private static LongRange CopyRange(LongRange range) => new(range.StartInclusive, range.EndExclusive);

    private static DavMultipartFile.FilePart CopyPart(DavMultipartFile.FilePart part) => new()
    {
        SegmentIds = part.SegmentIds.ToArray(),
        SegmentIdByteRange = CopyRange(part.SegmentIdByteRange),
        FilePartByteRange = CopyRange(part.FilePartByteRange),
    };
}
