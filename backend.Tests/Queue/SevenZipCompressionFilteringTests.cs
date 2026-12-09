using System.Buffers.Binary;
using System.Text;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Config;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Streams;
using NzbWebDAV.Utils;
using SharpCompress.Common;
using UsenetSharp.Models;
using UsenetSharp.Streams;
using FileInfo = NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos.GetFileInfosStep.FileInfo;

namespace NzbWebDAV.Tests.Queue;

public class SevenZipCompressionFilteringTests
{
    [Fact]
    public async Task SkipsCompressedSidecarAndMountsUncompressedVideoWithExactByteRange()
    {
        var nfoBytes = Encoding.UTF8.GetBytes("Release info payload");
        var videoBytes = Enumerable.Range(0, 1500).Select(i => (byte)(i & 0xFF)).ToArray();
        var archive = BuildMultiFolder7zArchive(
        [
            ("release.nfo", nfoBytes, nfoBytes.Length, CompressedLzma2: true),
            ("movie.mkv", videoBytes, videoBytes.Length, CompressedLzma2: false),
        ]);

        // Verify SevenZipUtil reports accurate per-entry compression methods.
        using (var inspectStream = new MemoryStream(archive, writable: false))
        {
            var entries = SevenZipUtil.GetSevenZipEntries(inspectStream);
            Assert.Equal(2, entries.Count);
            Assert.Equal(CompressionType.Unknown, entries[0].CompressionType);
            Assert.Equal("LZMA2", entries[0].CompressionMethod);
            Assert.Equal(CompressionType.None, entries[1].CompressionType);
            Assert.Equal("Copy", entries[1].CompressionMethod);
        }

        using var client = new SingleArchiveClient(archive);
        var processor = CreateProcessor(archive, client);
        var result = Assert.IsType<SevenZipProcessor.Result>(
            await processor.ProcessAsync(new InlineProgress<int>(_ => { })));

        var mounted = Assert.Single(result.SevenZipFiles);
        Assert.Equal("movie.mkv", mounted.PathWithinArchive);
        var part = Assert.Single(mounted.DavMultipartFileMeta.FileParts);
        Assert.Equal(32 + nfoBytes.Length, part.FilePartByteRange.StartInclusive);
        Assert.Equal(videoBytes.Length, part.FilePartByteRange.Count);
    }

    [Fact]
    public async Task RejectsArchiveWhenVideoIsCompressedEvenIfSidecarIsUncompressed()
    {
        var nfoBytes = Encoding.UTF8.GetBytes("Release info payload");
        var videoBytes = new byte[1024];
        var archive = BuildMultiFolder7zArchive(
        [
            ("release.nfo", nfoBytes, nfoBytes.Length, CompressedLzma2: false),
            ("movie.mkv", videoBytes, videoBytes.Length, CompressedLzma2: true),
        ]);

        using var client = new SingleArchiveClient(archive);
        var processor = CreateProcessor(archive, client);

        await Assert.ThrowsAsync<Unsupported7zCompressionMethodException>(
            () => processor.ProcessAsync(new InlineProgress<int>(_ => { })));
    }

    [Fact]
    public async Task RejectsArchiveWhenAllEntriesAreCompressed()
    {
        var videoBytes = new byte[1024];
        var archive = BuildMultiFolder7zArchive(
        [
            ("movie.mkv", videoBytes, videoBytes.Length, CompressedLzma2: true),
        ]);

        using var client = new SingleArchiveClient(archive);
        var processor = CreateProcessor(archive, client);

        await Assert.ThrowsAsync<Unsupported7zCompressionMethodException>(
            () => processor.ProcessAsync(new InlineProgress<int>(_ => { })));
    }

    private static SevenZipProcessor CreateProcessor(byte[] archive, INntpClient client)
    {
        var fileInfos = new List<FileInfo>
        {
            new()
            {
                FileName = "Test.Release.7z.001",
                First16KB = archive.Length <= 16_384 ? archive : archive[..16_384],
                FileSize = archive.Length,
                ReleaseDate = DateTimeOffset.UnixEpoch,
                NzbFile = new NzbFile
                {
                    Subject = "Test.Release.7z.001",
                    Segments = { new NzbSegment { MessageId = "vol-0", Bytes = archive.Length } },
                },
            },
        };
        return new SevenZipProcessor(fileInfos, client, new ConfigManager(), archivePassword: null, CancellationToken.None);
    }

    private static byte[] BuildMultiFolder7zArchive(
        IReadOnlyList<(string FileName, byte[] PackedData, long UnpackedSize, bool CompressedLzma2)> entries)
    {
        using var header = new MemoryStream();
        header.WriteByte(0x01); // kHeader
        header.WriteByte(0x04); // kMainStreamsInfo
        header.WriteByte(0x06); // kPackInfo
        Write7zUInt64(header, 0); // PackPos
        Write7zUInt64(header, (ulong)entries.Count); // NumPackStreams
        header.WriteByte(0x09); // kSize
        foreach (var entry in entries)
            Write7zUInt64(header, (ulong)entry.PackedData.Length);
        header.WriteByte(0x00); // kEnd (PackInfo)

        header.WriteByte(0x07); // kUnpackInfo
        header.WriteByte(0x0B); // kFolder
        Write7zUInt64(header, (ulong)entries.Count); // NumFolders
        header.WriteByte(0x00); // External = 0
        foreach (var entry in entries)
        {
            Write7zUInt64(header, 1); // NumCoders
            if (entry.CompressedLzma2)
            {
                header.WriteByte(0x21); // HasAttributes (0x20) | CodecIdSize (1)
                header.WriteByte(0x21); // LZMA2 codec ID
                Write7zUInt64(header, 1); // Properties size
                header.WriteByte(0x00); // LZMA2 dictionary prop
            }
            else
            {
                header.WriteByte(0x01); // CodecIdSize = 1, simple coder
                header.WriteByte(0x00); // Copy codec ID
            }
        }
        header.WriteByte(0x0C); // kCodersUnpackSize
        foreach (var entry in entries)
            Write7zUInt64(header, (ulong)entry.UnpackedSize);
        header.WriteByte(0x00); // kEnd (UnpackInfo)

        header.WriteByte(0x08); // kSubStreamsInfo
        header.WriteByte(0x00); // kEnd (SubStreamsInfo)
        header.WriteByte(0x00); // kEnd (MainStreamsInfo)

        header.WriteByte(0x05); // kFilesInfo
        Write7zUInt64(header, (ulong)entries.Count); // NumFiles
        using var names = new MemoryStream();
        foreach (var entry in entries)
            names.Write(Encoding.Unicode.GetBytes(entry.FileName + "\0"));
        var nameBytes = names.ToArray();
        header.WriteByte(0x11); // kName
        Write7zUInt64(header, (ulong)(1 + nameBytes.Length));
        header.WriteByte(0x00); // External = 0
        header.Write(nameBytes);
        header.WriteByte(0x00); // kEnd (FilesInfo)
        header.WriteByte(0x00); // kEnd (Header)

        var headerBytes = header.ToArray();
        var packedLength = entries.Sum(x => (long)x.PackedData.Length);
        var sigHeader = new byte[32];
        byte[] magic = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
        magic.CopyTo(sigHeader, 0);
        sigHeader[6] = 0x00;
        sigHeader[7] = 0x04;
        BinaryPrimitives.WriteUInt64LittleEndian(sigHeader.AsSpan(12, 8), (ulong)packedLength);
        BinaryPrimitives.WriteUInt64LittleEndian(sigHeader.AsSpan(20, 8), (ulong)headerBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(sigHeader.AsSpan(28, 4), RapidYencSharp.Crc32.Compute(headerBytes, 0));
        BinaryPrimitives.WriteUInt32LittleEndian(sigHeader.AsSpan(8, 4), RapidYencSharp.Crc32.Compute(sigHeader.AsSpan(12, 20), 0));

        using var archive = new MemoryStream(32 + (int)packedLength + headerBytes.Length);
        archive.Write(sigHeader);
        foreach (var entry in entries)
            archive.Write(entry.PackedData);
        archive.Write(headerBytes);
        return archive.ToArray();
    }

    private static void Write7zUInt64(Stream s, ulong value)
    {
        if (value < 0x80)
        {
            s.WriteByte((byte)value);
            return;
        }
        if (value < 0x4000)
        {
            s.WriteByte((byte)(0x80 | (value >> 8)));
            s.WriteByte((byte)(value & 0xFF));
            return;
        }
        throw new ArgumentOutOfRangeException(nameof(value));
    }

    private sealed class SingleArchiveClient(byte[] archive) : NntpClient
    {
        public override Task<long> GetFileSizeAsync(NzbFile file, CancellationToken ct) =>
            Task.FromResult((long)archive.Length);

        public override Task<UsenetYencHeader> GetYencHeadersAsync(string segmentId, CancellationToken ct) =>
            Task.FromResult(new UsenetYencHeader
            {
                FileName = segmentId,
                FileSize = archive.Length,
                PartOffset = 0,
                PartSize = archive.Length,
                PartNumber = 1,
                TotalParts = 1,
                LineLength = 128,
            });

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, CancellationToken cancellationToken) =>
            DecodedBodyAsync(segmentId, onConnectionReadyAgain: null, cancellationToken);

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken)
        {
            var header = new UsenetYencHeader
            {
                FileName = (string)segmentId,
                FileSize = archive.Length,
                PartOffset = 0,
                PartSize = archive.Length,
                PartNumber = 1,
                TotalParts = 1,
                LineLength = 128,
            };
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
            return Task.FromResult(new UsenetDecodedBodyResponse
            {
                ResponseCode = 222,
                ResponseMessage = "OK",
                SegmentId = segmentId,
                Stream = new StaticYencStream(archive, header),
            });
        }

        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public override void Dispose() { }
    }

    private sealed class StaticYencStream(byte[] bytes, UsenetYencHeader header) : YencStream(Stream.Null)
    {
        private readonly MemoryStream _inner = new(bytes, writable: false);
        public override ValueTask<UsenetYencHeader?> GetYencHeadersAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<UsenetYencHeader?>(header);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
