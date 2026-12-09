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
        return archive.Entries
            .Where(x => !x.IsDirectory)
            .Select((entry, index) => new SevenZipEntry(entry, archive, index, password))
            .ToList();
    }

    public class SevenZipEntry
    {
        public SevenZipEntry(SevenZipArchiveEntry entry, SevenZipArchive archive, int index, string? password)
        {
            Entry = entry;
            PathWithinArchive = entry.Key!;
            Size = entry.Size;
            CompressionType = entry.GetCompressionType();
            CompressionMethod = entry.GetCompressionDescription();
            IsEncrypted = entry.IsEncrypted;
            IsSolid = entry.IsSolid;
            AesParams = AesParams.FromCoderInfo(entry.GetAesCoderInfoProps(), password, entry.Size);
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
        public AesParams? AesParams { get; }
        public long FolderStartByteOffset { get; }
        public LongRange ByteRangeWithinArchive { get; }
    }
}
