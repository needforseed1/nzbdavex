using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Streams;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace NzbWebDAV.Utils;

public static class SevenZipUtil
{
    public static async Task<List<SevenZipEntry>> GetSevenZipEntriesAsync
    (
        Stream stream,
        string? password,
        CancellationToken ct
    )
    {
        await using var cancellableStream = new CancellableStream(stream, ct);
        return await Task.Run(() => GetSevenZipEntries(cancellableStream, password), ct).ConfigureAwait(false);
    }

    public static List<SevenZipEntry> GetSevenZipEntries(Stream stream, string? password = null)
    {
        using var archive = (SevenZipArchive)SevenZipArchive.OpenArchive(
            stream,
            new ReaderOptions() { Password = password }
        );
        var entries = archive.Entries
            .Where(x => !x.IsDirectory)
            .Select(entry => new SevenZipEntry(entry))
            .ToList();

        // SharpCompress marks only the second and later files as solid.
        // Include the first file and companions, in archive order, before filtering.
        foreach (var group in entries.Where(e => e.IsEncrypted && e.CompressionType == CompressionType.None)
                     .GroupBy(e => e.Entry.GetFolder(), ReferenceEqualityComparer.Instance))
        {
            var first = group.First();
            var packed = first.ByteRangeWithinArchive;
            var size = group.Sum(e => e.Size);
            if (!first.Entry.IsStoredAesStream() || size < 0 || size > long.MaxValue - 15 ||
                packed.Count != (size + 15) / 16 * 16 || packed.StartInclusive < 0 ||
                packed.StartInclusive > stream.Length - packed.Count)
                throw new InvalidDataException("Invalid or unsupported encrypted 7z folder layout.");

            var aes = AesParams.FromCoderInfo(first.Entry.GetAesCoderInfoProps(), password, size);
            if (aes is null) continue; // The processor reports the missing password.
            long offset = 0;
            foreach (var member in group)
            {
                if (member.Size < 0 || member.Size > size - offset)
                    throw new InvalidDataException("Invalid encrypted 7z member size.");
                member.MapEncryptedMember(packed.StartInclusive, offset, aes);
                offset += member.Size;
            }
        }
        return entries;
    }

    public class SevenZipEntry
    {
        internal SevenZipEntry(SevenZipArchiveEntry entry)
        {
            Entry = entry;
            PathWithinArchive = entry.Key!;
            Size = entry.Size;
            CompressionType = entry.GetCompressionType();
            CompressionMethod = entry.GetCompressionDescription();
            IsEncrypted = entry.HasStream() && entry.IsEncrypted;
            IsSolid = entry.IsSolid;
            FolderStartByteOffset = entry.GetFolderStartByteOffset();
            var (startOffset, byteLength) = entry.GetArchiveByteSpan();
            ByteRangeWithinArchive = LongRange.FromStartAndSize(startOffset, byteLength);
        }

        public SevenZipArchiveEntry Entry { get; }
        public string PathWithinArchive { get; }
        public long Size { get; }
        public CompressionType CompressionType { get; }
        public string CompressionMethod { get; }
        public bool IsEncrypted { get; }
        public bool IsSolid { get; }
        public AesParams? AesParams { get; private set; }
        public long FolderStartByteOffset { get; }
        public LongRange ByteRangeWithinArchive { get; private set; }

        internal void MapEncryptedMember(long folderStart, long offset, AesParams folderAes)
        {
            // CBC seeking requires only the preceding block as IV. Avoid
            // mapping the whole archive into every subtitle or later episode.
            var start = Math.Max(0, offset / 16 * 16 - 16);
            var end = (offset + Size + 15) / 16 * 16;
            ByteRangeWithinArchive = new LongRange(folderStart + start, folderStart + end);
            AesParams = new AesParams
            {
                Key = folderAes.Key,
                Iv = folderAes.Iv,
                DecodedSize = Size,
                DecodedPrefixLength = checked((byte)(offset - start))
            };
        }
    }
}
