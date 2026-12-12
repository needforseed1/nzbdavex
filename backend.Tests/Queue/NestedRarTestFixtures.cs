using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NWebDav.Server.Props;
using NWebDav.Server.Stores;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Par2Recovery.Packets;
using NzbWebDAV.Queue;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using NzbWebDAV.Tests.Services;
using NzbWebDAV.WebDav.Base;
using NzbWebDAV.Websocket;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Tests.Queue;

internal static class SyntheticRarArchiveBuilder
{
    internal sealed record EntrySpec(
        string Path,
        byte[] Data,
        byte CompressionMethod = 0,
        bool EncryptedPayload = false,
        bool IsSolid = false);

    internal sealed record VolumeEntryChunk(
        string Path,
        byte[] Data,
        long TotalUncompressedSize,
        bool IsSplitBefore,
        bool IsSplitAfter,
        byte CompressionMethod = 0,
        bool EncryptedPayload = false,
        bool IsSolid = false);

    internal sealed record BuiltVolume(string FileName, byte[] Bytes);

    internal static byte[] CreateDeterministicBytes(int length, int seed)
    {
        var data = new byte[length];
        var state = (uint)(seed * 2654435761u + 0x9E3779B9u);
        for (var i = 0; i < length; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            data[i] = (byte)(state ^ (uint)(i * 31));
        }

        return data;
    }

    internal static BuiltVolume BuildSingleVolume(
        string fileName,
        bool rar5,
        IReadOnlyList<EntrySpec> entries,
        bool encryptedHeaders = false,
        bool isSolidArchive = false,
        string? password = null)
    {
        var chunks = entries.Select(e => new VolumeEntryChunk(
            e.Path,
            e.Data,
            e.Data.Length,
            IsSplitBefore: false,
            IsSplitAfter: false,
            e.CompressionMethod,
            e.EncryptedPayload,
            e.IsSolid)).ToList();

        var bytes = BuildVolumeBytes(
            rar5,
            chunks,
            isMultiVolume: false,
            isFirstVolume: true,
            volumeNumber: 0,
            encryptedHeaders: encryptedHeaders,
            isSolidArchive: isSolidArchive,
            password: password);

        return new BuiltVolume(fileName, bytes);
    }

    internal static List<BuiltVolume> BuildMultiVolume(
        string[] volumeFileNames,
        bool rar5,
        IReadOnlyList<EntrySpec> entries,
        int[] payloadLimitsPerVolume,
        bool encryptedHeaders = false,
        bool isSolidArchive = false,
        string? password = null,
        bool omitRar4FirstVolumeFlag = false)
    {
        if (volumeFileNames.Length == 0)
            throw new ArgumentException("At least one volume filename is required.", nameof(volumeFileNames));
        if (payloadLimitsPerVolume.Length != volumeFileNames.Length - 1)
            throw new ArgumentException(
                "payloadLimitsPerVolume must have volumeFileNames.Length - 1 entries.",
                nameof(payloadLimitsPerVolume));

        var perVolumeChunks = Enumerable.Range(0, volumeFileNames.Length)
            .Select(_ => new List<VolumeEntryChunk>())
            .ToList();

        var volIdx = 0;
        var usedInCurrentVol = 0;

        foreach (var entry in entries)
        {
            var offset = 0;
            if (entry.Data.Length == 0)
            {
                perVolumeChunks[volIdx].Add(new VolumeEntryChunk(
                    entry.Path,
                    [],
                    0,
                    IsSplitBefore: false,
                    IsSplitAfter: false,
                    entry.CompressionMethod,
                    entry.EncryptedPayload,
                    entry.IsSolid));
                continue;
            }

            while (offset < entry.Data.Length)
            {
                var remaining = entry.Data.Length - offset;
                int take;
                if (volIdx < payloadLimitsPerVolume.Length)
                {
                    var room = payloadLimitsPerVolume[volIdx] - usedInCurrentVol;
                    if (room <= 0)
                    {
                        volIdx++;
                        usedInCurrentVol = 0;
                        continue;
                    }
                    take = Math.Min(remaining, room);
                }
                else
                {
                    take = remaining;
                }

                var isSplitBefore = offset > 0;
                var isSplitAfter = offset + take < entry.Data.Length;
                perVolumeChunks[volIdx].Add(new VolumeEntryChunk(
                    entry.Path,
                    entry.Data[offset..(offset + take)],
                    entry.Data.Length,
                    isSplitBefore,
                    isSplitAfter,
                    entry.CompressionMethod,
                    entry.EncryptedPayload,
                    entry.IsSolid));

                offset += take;
                usedInCurrentVol += take;

                if (isSplitAfter)
                {
                    volIdx++;
                    usedInCurrentVol = 0;
                }
            }
        }

        var result = new List<BuiltVolume>(volumeFileNames.Length);
        for (var i = 0; i < volumeFileNames.Length; i++)
        {
            var bytes = BuildVolumeBytes(
                rar5,
                perVolumeChunks[i],
                isMultiVolume: volumeFileNames.Length > 1,
                isFirstVolume: i == 0 && !omitRar4FirstVolumeFlag,
                volumeNumber: i,
                encryptedHeaders: encryptedHeaders,
                isSolidArchive: isSolidArchive,
                password: password);
            result.Add(new BuiltVolume(volumeFileNames[i], bytes));
        }

        return result;
    }

    private static byte[] BuildVolumeBytes(
        bool rar5,
        IReadOnlyList<VolumeEntryChunk> chunks,
        bool isMultiVolume,
        bool isFirstVolume,
        int volumeNumber,
        bool encryptedHeaders,
        bool isSolidArchive,
        string? password)
    {
        var crypto = (encryptedHeaders || chunks.Any(c => c.EncryptedPayload))
            ? new RarPrefixFixture(rar5)
            : null;
        if (password is not null && password != RarPrefixFixture.Password)
            throw new ArgumentException($"Use RarPrefixFixture.Password ('{RarPrefixFixture.Password}') for synthetic encryption.");

        using var ms = new MemoryStream();
        if (!rar5)
        {
            ms.Write([0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00]);
            var archiveFlags =
                (isMultiVolume ? 0x0001 : 0) |
                (isSolidArchive ? 0x0008 : 0) |
                (encryptedHeaders ? 0x0080 : 0) |
                (isFirstVolume ? 0x0100 : 0);
            ms.Write(Header4(0x73, archiveFlags, new byte[6]));

            if (encryptedHeaders)
            {
                using var inner = new MemoryStream();
                foreach (var chunk in chunks)
                {
                    var hdr = BuildFileHeader4(chunk, crypto);
                    inner.Write(hdr);
                    inner.Write(chunk.EncryptedPayload ? crypto!.Encrypt(chunk.Data) : chunk.Data);
                }

                inner.Write(Header4(0x7B, 0x4000, []));
                ms.Write(crypto!.Salt);
                ms.Write(crypto.Encrypt(inner.ToArray()));
            }
            else
            {
                foreach (var chunk in chunks)
                {
                    var payload = chunk.EncryptedPayload ? crypto!.Encrypt(chunk.Data) : chunk.Data;
                    ms.Write(BuildFileHeader4(chunk with { Data = payload }, crypto));
                    ms.Write(payload);
                }

                // EndArchive header (RAR4 type 0x7B)
                ms.Write(Header4(0x7B, 0x4000, []));
            }
        }
        else
        {
            ms.Write([0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00]);
            var archiveFlags =
                (isMultiVolume ? 0x0001 : 0) |
                (isMultiVolume && !isFirstVolume ? 0x0002 : 0) |
                (isSolidArchive ? 0x0004 : 0);
            var archiveBody = new List<byte> { 1, 0 };
            archiveBody.AddRange(VInt((ulong)archiveFlags));
            if (isMultiVolume && !isFirstVolume)
                archiveBody.AddRange(VInt((ulong)volumeNumber));
            var archiveHeader = Header5(archiveBody.ToArray());

            if (encryptedHeaders)
            {
                var cryptoHeader = Header5([4, 0, ..BuildCryptoInfo5(crypto!, includeIv: false)]);
                ms.Write(cryptoHeader);
                ms.Write(crypto!.Iv);
                ms.Write(crypto.Encrypt(archiveHeader));
                foreach (var chunk in chunks)
                {
                    var payload = chunk.EncryptedPayload ? crypto.Encrypt(chunk.Data) : chunk.Data;
                    var fh = BuildFileHeader5(chunk with { Data = payload }, crypto);
                    ms.Write(crypto.Iv);
                    ms.Write(crypto.Encrypt(fh));
                    ms.Write(payload);
                }
            }
            else
            {
                ms.Write(archiveHeader);
                foreach (var chunk in chunks)
                {
                    var payload = chunk.EncryptedPayload ? crypto!.Encrypt(chunk.Data) : chunk.Data;
                    ms.Write(BuildFileHeader5(chunk with { Data = payload }, crypto));
                    ms.Write(payload);
                }

                // EndArchive header (RAR5 type 5)
                var endFlags = isMultiVolume ? 1UL : 0UL;
                ms.Write(Header5([5, 0, ..VInt(endFlags)]));
            }
        }

        return ms.ToArray();
    }

    private static byte[] BuildFileHeader4(VolumeEntryChunk chunk, RarPrefixFixture? crypto)
    {
        var filename = Encoding.UTF8.GetBytes(chunk.Path);
        using var body = new MemoryStream();
        using var w = new BinaryWriter(body);
        w.Write((uint)chunk.Data.Length);
        w.Write((uint)chunk.TotalUncompressedSize);
        w.Write((byte)3); // Host OS: Unix
        w.Write(0u); // File CRC
        w.Write(0u); // File time
        w.Write((byte)29); // Unpack version
        w.Write((byte)(0x30 + chunk.CompressionMethod));
        w.Write((ushort)filename.Length);
        w.Write(0u); // File attributes
        w.Write(filename);
        if (chunk.EncryptedPayload)
            w.Write(crypto!.Salt);

        var flags = 0x8000
                    | (chunk.IsSplitBefore ? 0x0001 : 0)
                    | (chunk.IsSplitAfter ? 0x0002 : 0)
                    | (chunk.EncryptedPayload ? 0x0404 : 0)
                    | (chunk.IsSolid ? 0x0010 : 0);
        return Header4(0x74, flags, body.ToArray());
    }

    private static byte[] BuildFileHeader5(VolumeEntryChunk chunk, RarPrefixFixture? crypto)
    {
        var filename = Encoding.UTF8.GetBytes(chunk.Path);
        var extra = chunk.EncryptedPayload
            ? Record5([1, ..BuildCryptoInfo5(crypto!, includeIv: true)])
            : [];

        var headerFlags = 0x0002UL // DATA_AREA
                          | (chunk.IsSplitBefore ? 0x0008UL : 0UL)
                          | (chunk.IsSplitAfter ? 0x0010UL : 0UL)
                          | (chunk.EncryptedPayload ? 0x0001UL : 0UL);

        var compInfo = (ulong)((uint)(chunk.CompressionMethod & 0x7) << 7)
                       | (chunk.IsSolid ? 0x40UL : 0UL);

        var content = new List<byte> { 2 }; // File header type
        content.AddRange(VInt(headerFlags));
        if (chunk.EncryptedPayload)
            content.AddRange(VInt((ulong)extra.Length));
        content.AddRange(VInt((ulong)chunk.Data.Length)); // data size
        content.Add(0); // file flags
        content.AddRange(VInt((ulong)chunk.TotalUncompressedSize));
        content.Add(0); // file attributes
        content.AddRange(VInt(compInfo));
        content.Add(1); // Host OS: Unix
        content.AddRange(VInt((ulong)filename.Length));
        content.AddRange(filename);
        content.AddRange(extra);
        return Header5(content.ToArray());
    }

    private static byte[] BuildCryptoInfo5(RarPrefixFixture crypto, bool includeIv)
    {
        var derived = SharpCompress.Common.Rar.CryptKey5.GenerateRarPBKDF2Key(
            RarPrefixFixture.Password, [..crypto.Salt, 0, 0, 0, 1], 1 << crypto.WorkFactor, 16);
        var check = new byte[8];
        for (var i = 0; i < 32; i++) check[i % 8] ^= derived[2][i];
        return [0, 1, (byte)crypto.WorkFactor, ..crypto.Salt, ..(includeIv ? crypto.Iv : []), ..check, ..SHA256.HashData(check)[..4]];
    }

    internal static byte[] Header4(byte type, int flags, byte[] body)
    {
        using var s = new MemoryStream();
        using var w = new BinaryWriter(s);
        w.Write(type);
        w.Write((ushort)flags);
        w.Write((ushort)(7 + body.Length));
        w.Write(body);
        var data = s.ToArray();
        return [..BitConverter.GetBytes((ushort)Crc32(data)), ..data];
    }

    private static byte[] Header5(byte[] body)
    {
        byte[] data = [..VInt((ulong)body.Length), ..body];
        return [..BitConverter.GetBytes(Crc32(data)), ..data];
    }

    private static byte[] Record5(byte[] body) => [..VInt((ulong)body.Length), ..body];

    private static byte[] VInt(ulong value)
    {
        var result = new List<byte>();
        do
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            result.Add((byte)(b | (value > 0 ? 0x80 : 0)));
        } while (value > 0);

        return result.ToArray();
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = uint.MaxValue;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0);
        }

        return ~crc;
    }

    internal static byte[] BuildPar2Index(IReadOnlyList<(string FileName, byte[] Bytes)> files)
    {
        using var ms = new MemoryStream();
        foreach (var (name, data) in files)
        {
            var fullHash = MD5.HashData(data);
            var first16kHash = MD5.HashData(data.AsSpan(0, Math.Min(16 * 1024, data.Length)));
            var fileId = MD5.HashData([..first16kHash, ..BitConverter.GetBytes((ulong)data.Length), ..Encoding.UTF8.GetBytes(name)]);
            var nameBytes = Encoding.UTF8.GetBytes(name);
            var body = new byte[56 + (nameBytes.Length + 3) / 4 * 4];
            fileId.CopyTo(body, 0);
            fullHash.CopyTo(body, 16);
            first16kHash.CopyTo(body, 32);
            BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(48), (ulong)data.Length);
            nameBytes.CopyTo(body, 56);

            var packet = new byte[64 + body.Length];
            Encoding.ASCII.GetBytes("PAR2\0PKT").CopyTo(packet, 0);
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(8), (ulong)packet.Length);
            Encoding.ASCII.GetBytes(FileDesc.PacketType).CopyTo(packet, 48);
            body.CopyTo(packet, 64);
            MD5.HashData(packet.AsSpan(32)).CopyTo(packet, 16);
            ms.Write(packet);
        }

        return ms.ToArray();
    }
}

internal sealed class SyntheticNntpClient : NntpClient
{
    internal sealed record SegmentEntry(
        string MessageId,
        string FileName,
        long FileSize,
        long PartOffset,
        int PartNumber,
        int TotalParts,
        byte[] Data);

    private readonly Dictionary<string, SegmentEntry> _segments = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _bodyReads = new();
    private readonly ConcurrentQueue<string> _statChecks = new();
    public Func<string, Exception?>? OnBodyRead { get; set; }

    public IReadOnlyList<string> BodyReads => _bodyReads.ToArray();
    public IReadOnlyList<string> StatChecks => _statChecks.ToArray();

    public NzbFile AddFile(string fileName, byte[] data, int maxSegmentSize, string idPrefix)
    {
        var nzbFile = new NzbFile
        {
            Subject = $"[1/1] - \"{fileName}\" yEnc (1/1)",
        };

        var totalParts = Math.Max(1, (data.Length + maxSegmentSize - 1) / maxSegmentSize);
        for (var i = 0; i < totalParts; i++)
        {
            var offset = i * maxSegmentSize;
            var len = Math.Min(maxSegmentSize, data.Length - offset);
            var slice = data[offset..(offset + len)];
            var msgId = $"{idPrefix}-{i}@test.nzb";

            _segments[msgId] = new SegmentEntry(
                msgId,
                fileName,
                data.Length,
                offset,
                i + 1,
                totalParts,
                slice);

            nzbFile.Segments.Add(new NzbSegment
            {
                Number = i + 1,
                Bytes = Math.Max(1, len),
                MessageId = msgId,
            });
        }

        return nzbFile;
    }

    public static MemoryStream BuildNzbXmlStream(IReadOnlyList<NzbFile> files)
    {
        XNamespace ns = "http://www.newzbin.com/DTD/2003/nzb";
        var doc = new XDocument(
            new XElement(ns + "nzb",
                files.Select(f =>
                    new XElement(ns + "file",
                        new XAttribute("poster", "tester@example.com"),
                        new XAttribute("date", 1_700_000_000L),
                        new XAttribute("subject", f.Subject ?? ""),
                        new XElement(ns + "groups",
                            new XElement(ns + "group", "alt.binaries.test")),
                        new XElement(ns + "segments",
                            f.Segments.Select(s =>
                                new XElement(ns + "segment",
                                    new XAttribute("bytes", s.Bytes),
                                    new XAttribute("number", s.Number ?? 1),
                                    s.MessageId ?? "")))))));

        var ms = new MemoryStream();
        doc.Save(ms);
        ms.Position = 0;
        return ms;
    }

    public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = segmentId.ToString();
        _statChecks.Enqueue(id);
        var exists = _segments.ContainsKey(id);
        return Task.FromResult(new UsenetStatResponse
        {
            ArticleExists = exists,
            ResponseCode = exists ? 223 : 430,
            ResponseMessage = exists ? "article exists" : "no such article",
        });
    }

    public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
        SegmentId segmentId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = segmentId.ToString();
        _bodyReads.Enqueue(id);

        if (OnBodyRead?.Invoke(id) is { } injected)
            throw injected;

        if (!_segments.TryGetValue(id, out var entry))
            throw new UsenetArticleNotFoundException(id);

        return Task.FromResult(new UsenetDecodedBodyResponse
        {
            SegmentId = segmentId,
            ResponseCode = 222,
            ResponseMessage = "body follows",
            Stream = new SyntheticYencStream(entry),
        });
    }

    public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
        SegmentId segmentId,
        Action<ArticleBodyResult>? onConnectionReadyAgain,
        CancellationToken cancellationToken)
    {
        var result = DecodedBodyAsync(segmentId, cancellationToken);
        onConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
        return result;
    }

    public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
        SegmentId segmentId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = segmentId.ToString();
        _bodyReads.Enqueue(id);

        if (OnBodyRead?.Invoke(id) is { } injected)
            throw injected;

        if (!_segments.TryGetValue(id, out var entry))
            throw new UsenetArticleNotFoundException(id);

        var headers = new UsenetArticleHeader
        {
            Headers = new Dictionary<string, string>
            {
                ["Date"] = "Tue, 14 Nov 2023 22:13:20 +0000",
            },
        };

        return Task.FromResult(new UsenetDecodedArticleResponse
        {
            SegmentId = segmentId,
            ResponseCode = 220,
            ResponseMessage = "article follows",
            ArticleHeaders = headers,
            Stream = new SyntheticYencStream(entry),
        });
    }

    public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
        SegmentId segmentId,
        Action<ArticleBodyResult>? onConnectionReadyAgain,
        CancellationToken cancellationToken)
    {
        var result = DecodedArticleAsync(segmentId, cancellationToken);
        onConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
        return result;
    }

    public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
    public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
    public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
    public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException();
    public override void Dispose() { }

    private sealed class SyntheticYencStream(SegmentEntry entry) : YencStream(Stream.Null)
    {
        private readonly MemoryStream _body = new(entry.Data, writable: false);

        public override ValueTask<UsenetYencHeader?> GetYencHeadersAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<UsenetYencHeader?>(new UsenetYencHeader
            {
                FileName = entry.FileName,
                FileSize = entry.FileSize,
                PartSize = entry.Data.Length,
                PartOffset = entry.PartOffset,
                PartNumber = entry.PartNumber,
                TotalParts = entry.TotalParts,
                LineLength = 128,
            });

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _body.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _body.ReadAsync(buffer, offset, count, cancellationToken);
    }
}

internal sealed class QueueImportHarness : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly string _tempConfigDir;

    public DavDatabaseContext DbContext { get; }
    public DavDatabaseClient DbClient { get; }
    public ConfigManager ConfigManager { get; }

    private QueueImportHarness(
        SqliteConnection connection,
        DavDatabaseContext dbContext,
        ConfigManager configManager,
        string tempConfigDir)
    {
        _connection = connection;
        DbContext = dbContext;
        DbClient = new DavDatabaseClient(dbContext);
        ConfigManager = configManager;
        _tempConfigDir = tempConfigDir;
    }

    public static async Task<QueueImportHarness> CreateAsync(
        bool lazyRarParsing,
        bool ensureImportableVideo = true,
        string ensureArticleExistenceCategories = "")
    {
        var tempDir = Path.Combine(
            Directory.Exists("/tmp/opencode") ? "/tmp/opencode" : Path.GetTempPath(),
            $"nzbdavex-nested-rar-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite(connection)
            .Options;
        var ctx = new DavDatabaseContext(options);
        await ctx.Database.EnsureCreatedAsync();

        ctx.Items.Add(new DavItem
        {
            Id = DavItem.Root.Id,
            IdPrefix = "00000",
            ParentId = null,
            Name = DavItem.Root.Name,
            FileSize = null,
            Type = DavItem.Root.Type,
            SubType = DavItem.Root.SubType,
            Path = DavItem.Root.Path,
        });
        ctx.Items.Add(new DavItem
        {
            Id = DavItem.ContentFolder.Id,
            IdPrefix = "00000",
            ParentId = DavItem.Root.Id,
            Name = DavItem.ContentFolder.Name,
            FileSize = null,
            Type = DavItem.ContentFolder.Type,
            SubType = DavItem.ContentFolder.SubType,
            Path = DavItem.ContentFolder.Path,
        });
        await ctx.SaveChangesAsync();

        var config = new ConfigManager();
        config.UpdateValues(
        [
            new ConfigItem { ConfigName = "api.lazy-rar-parsing", ConfigValue = lazyRarParsing ? "true" : "false" },
            new ConfigItem { ConfigName = "api.ensure-importable-video", ConfigValue = ensureImportableVideo ? "true" : "false" },
            new ConfigItem { ConfigName = "api.ensure-article-existence-categories", ConfigValue = ensureArticleExistenceCategories },
            new ConfigItem { ConfigName = "api.ensure-article-existence-mode", ConfigValue = "full" },
            new ConfigItem { ConfigName = "play.watchdog-enabled", ConfigValue = "false" },
            new ConfigItem { ConfigName = "general.import-strategy", ConfigValue = "symlinks" },
        ]);

        return new QueueImportHarness(connection, ctx, config, tempDir);
    }

    public async Task<HistoryItem> ImportNzbAsync(
        SyntheticNntpClient client,
        IReadOnlyList<NzbFile> files,
        string jobName = "Test.Release.S01E02",
        string? fileName = null,
        string category = "tv",
        CancellationToken ct = default)
    {
        using var blobScope = BlobStore.UseConfigPathOverride(_tempConfigDir);
        await using var nzbStream = SyntheticNntpClient.BuildNzbXmlStream(files);
        var queueItem = new QueueItem
        {
            Id = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow,
            FileName = fileName ?? $"{jobName}.nzb",
            JobName = jobName,
            NzbFileSize = nzbStream.Length,
            TotalSegmentBytes = files.Sum(f => f.Segments.Sum(s => s.Bytes)),
            Category = category,
            Priority = QueueItem.PriorityOption.Normal,
            PostProcessing = QueueItem.PostProcessingOption.None,
        };

        DbContext.QueueItems.Add(queueItem);
        await DbContext.SaveChangesAsync(ct);
        DbContext.ClearChangeTracker();

        var processor = new QueueItemProcessor(
            queueItem,
            nzbStream,
            DbClient,
            client,
            ConfigManager,
            new WebsocketManager(),
            new ProviderUsageTracker(),
            new WatchdogLog(),
            new QueueItemSourceTracker(),
            new Progress<int>(),
            new Progress<int?>(),
            new ConcurrentDictionary<Guid, int>(),
            new ConcurrentDictionary<Guid, int>(),
            firstSegmentsCompleted: () => { },
            ct);

        await processor.ProcessAsync();

        var history = await DbContext.HistoryItems
            .AsNoTracking()
            .SingleAsync(h => h.Id == queueItem.Id, ct);
        return history;
    }

    public async Task<List<DavItem>> GetPublishedFilesAsync(Guid historyItemId)
    {
        return await DbContext.Items
            .AsNoTracking()
            .Where(i => i.HistoryItemId == historyItemId && i.Type != DavItem.ItemType.Directory)
            .OrderBy(i => i.Path)
            .ToListAsync();
    }

    public IDisposable UseBlobStore() => BlobStore.UseConfigPathOverride(_tempConfigDir);

    public async Task<DavMultipartFile> LoadMultipartFileAsync(DavItem item)
    {
        using var blobScope = BlobStore.UseConfigPathOverride(_tempConfigDir);
        var mpf = await DbClient.GetDavMultipartFileAsync(item);
        return Assert.IsType<DavMultipartFile>(mpf);
    }

    public static async Task<(int StatusCode, string ContentRange, long? ContentLength, byte[] Body)>
        ExecuteWebDavRangeRequestAsync(
            DavMultipartFile multipartFile,
            string fileName,
            INntpClient client,
            string rangeHeader)
    {
        var store = new SingleMultipartStore(fileName, multipartFile, client);
        var handler = new GetAndHeadHandlerPatch(
            store,
            new ProviderUsageTracker(),
            new ActiveReadRegistry(),
            new ConfigManager(),
            new PlaybackSessionStats());

        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost");
        context.Request.Path = $"/{fileName}";
        context.Request.Headers.Range = rangeHeader;
        using var output = new MemoryStream();
        context.Response.Body = output;

        var handled = await handler.HandleRequestAsync(context);
        Assert.True(handled);

        return (
            context.Response.StatusCode,
            context.Response.Headers.ContentRange.ToString(),
            context.Response.ContentLength,
            output.ToArray());
    }

    public async ValueTask DisposeAsync()
    {
        await DbContext.DisposeAsync();
        await _connection.DisposeAsync();
        try
        {
            if (Directory.Exists(_tempConfigDir))
                Directory.Delete(_tempConfigDir, recursive: true);
        }
        catch
        {
            // best-effort temp cleanup
        }
    }

    private sealed class SingleMultipartStore(string name, DavMultipartFile mpf, INntpClient client) : IStore
    {
        public Task<IStoreItem?> GetItemAsync(Uri uri, CancellationToken cancellationToken) =>
            Task.FromResult<IStoreItem?>(new SingleMultipartStoreItem(name, mpf, client));

        public Task<IStoreCollection?> GetCollectionAsync(Uri uri, CancellationToken cancellationToken) =>
            Task.FromResult<IStoreCollection?>(null);
    }

    private sealed class SingleMultipartStoreItem(string name, DavMultipartFile mpf, INntpClient client) : IStoreItem
    {
        private readonly DavMultipartFile _mpf = mpf;
        public string Name => name;
        public string UniqueKey => _mpf.Id.ToString();
        public IPropertyManager PropertyManager => new PropertyManager<SingleMultipartStoreItem>(
        [
            new DavGetContentLength<SingleMultipartStoreItem>
            {
                Getter = item => item._mpf.Metadata.FileParts.Sum(p => p.FilePartByteRange.Count),
            },
        ]);

        public Task<Stream> GetReadableStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new DavMultipartFileStream(_mpf, client, readAheadBytes: 0, resolver: null));

        public Task<NWebDav.Server.DavStatusCode> UploadFromStreamAsync(Stream source, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StoreItemResult> CopyAsync(
            IStoreCollection destination, string name, bool overwrite, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
