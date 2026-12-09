using System.Security.Cryptography;
using System.Text;
using NzbWebDAV.Models;
using SharpCompress.Common.Rar;

namespace NzbWebDAV.Tests.Services;

// Real format headers with generated data, CRCs and AES encryption. No media
// fixtures or external archive tools are needed to exercise cached-only parsing.
internal sealed class RarPrefixFixture
{
    internal const string Password = "warmup-test";
    internal readonly bool Rar5;
    internal readonly byte[] Salt;
    internal readonly byte[] Key;
    internal readonly byte[] Iv;
    private readonly byte[] _check;
    internal const int Lg2 = 3;
    internal readonly int WorkFactor;

    internal RarPrefixFixture(bool rar5, byte saltOffset = 0, int lg2 = Lg2)
    {
        Rar5 = rar5;
        WorkFactor = lg2;
        Salt = Enumerable.Range(1, rar5 ? 16 : 8).Select(i => (byte)(i + saltOffset)).ToArray();
        if (rar5)
        {
            var derived = CryptKey5.GenerateRarPBKDF2Key(Password, [..Salt, 0, 0, 0, 1], 1 << WorkFactor, 16);
            Key = derived[0];
            Iv = Enumerable.Range(30, 16).Select(i => (byte)i).ToArray();
            _check = new byte[8];
            for (var i = 0; i < 32; i++) _check[i % 8] ^= derived[2][i];
        }
        else
        {
            var material = CryptKey3.DeriveKey(Password, Salt);
            Key = material.Key;
            Iv = material.InitV;
            _check = [];
        }
    }

    internal AesParams Aes(long total) => new() { Key = Key.ToArray(), Iv = Iv.ToArray(), DecodedSize = total };

    internal byte[] Volume(long packedSize, long total, bool first, bool last,
        bool encryptedPayload = false, bool encryptedHeaders = false, string name = "movie.mkv",
        int volumeNumber = 1)
    {
        var fileHeader = FileHeader(packedSize, total, first, last, encryptedPayload, name);
        if (!Rar5)
        {
            var archive = Header4(0x73, 1 | (first ? 0x100 : 0) | (encryptedHeaders ? 0x80 : 0), new byte[6]);
            return [0x52, 0x61, 0x72, 0x21, 0x1a, 0x07, 0, ..archive,
                ..(encryptedHeaders ? Salt.Concat(Encrypt(fileHeader)).ToArray() : fileHeader)];
        }
        var archive5 = Header5(first ? [1, 0, 1] : [1, 0, 3, ..VInt((ulong)volumeNumber)]);
        byte[] signature = [0x52, 0x61, 0x72, 0x21, 0x1a, 0x07, 1, 0];
        if (!encryptedHeaders) return [..signature, ..archive5, ..fileHeader];
        var cryptoHeader = Header5([4, 0, ..CryptoInfo(includeIv: false)]);
        return [..signature, ..cryptoHeader, ..Iv, ..Encrypt(archive5), ..Iv, ..Encrypt(fileHeader)];
    }

    internal byte[] FirstVolumeWithLeadingFiles(
        IReadOnlyList<(string Name, byte[] Data)> leadingFiles,
        long mainPackedSize,
        long mainTotalSize,
        bool mainLast = false,
        string mainName = "movie.mkv")
    {
        using var ms = new MemoryStream();
        if (!Rar5)
        {
            ms.Write([0x52, 0x61, 0x72, 0x21, 0x1a, 0x07, 0]);
            ms.Write(Header4(0x73, 1 | 0x100, new byte[6]));
        }
        else
        {
            ms.Write([0x52, 0x61, 0x72, 0x21, 0x1a, 0x07, 1, 0]);
            ms.Write(Header5([1, 0, 1]));
        }

        foreach (var (name, data) in leadingFiles)
        {
            ms.Write(FileHeader(data.Length, data.Length, first: true, last: true, encryptedPayload: false, name: name));
            ms.Write(data);
        }

        ms.Write(FileHeader(mainPackedSize, mainTotalSize, first: true, last: mainLast, encryptedPayload: false, name: mainName));
        return ms.ToArray();
    }

    private byte[] FileHeader(long packedSize, long total, bool first, bool last,
        bool encryptedPayload, string name)
    {
        var filename = Encoding.UTF8.GetBytes(name);
        if (!Rar5)
        {
            using var body = new MemoryStream();
            using var w = new BinaryWriter(body);
            w.Write((uint)packedSize); w.Write((uint)total); w.Write((byte)3); w.Write(0u);
            w.Write(0u); w.Write((byte)29); w.Write((byte)0x30); w.Write((ushort)filename.Length);
            w.Write(0u); w.Write(filename);
            if (encryptedPayload) w.Write(Salt);
            return Header4(0x74, 0x8000 | (first ? 0 : 1) | (last ? 0 : 2) |
                (encryptedPayload ? 0x404 : 0), body.ToArray());
        }
        var extra = encryptedPayload ? Record5([1, ..CryptoInfo(includeIv: true)]) : [];
        var content = new List<byte> { 2 };
        content.AddRange(VInt((ulong)(2 | (first ? 0 : 8) | (last ? 0 : 16) | (encryptedPayload ? 1 : 0))));
        if (encryptedPayload) content.AddRange(VInt((ulong)extra.Length));
        content.AddRange(VInt((ulong)packedSize));
        content.Add(0); content.AddRange(VInt((ulong)total)); // file flags, unpacked size
        content.AddRange([0, 0, 1]); // attrs, m0, Unix
        content.AddRange(VInt((ulong)filename.Length)); content.AddRange(filename); content.AddRange(extra);
        return Header5(content.ToArray());
    }

    internal byte[] Encrypt(byte[] clear)
    {
        var padded = new byte[(clear.Length + 15) / 16 * 16];
        clear.CopyTo(padded, 0);
        using var aes = System.Security.Cryptography.Aes.Create();
        aes.Key = Key;
        return aes.EncryptCbc(padded, Iv, PaddingMode.None);
    }

    private byte[] CryptoInfo(bool includeIv) =>
        [0, 1, (byte)WorkFactor, ..Salt, ..(includeIv ? Iv : []), .._check, ..SHA256.HashData(_check)[..4]];

    private static byte[] Header4(byte type, int flags, byte[] body)
    {
        using var s = new MemoryStream();
        using var w = new BinaryWriter(s);
        w.Write(type); w.Write((ushort)flags); w.Write((ushort)(7 + body.Length)); w.Write(body);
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
        do { var b = (byte)(value & 127); value >>= 7; result.Add((byte)(b | (value > 0 ? 128 : 0))); } while (value > 0);
        return result.ToArray();
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = uint.MaxValue;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0);
        }
        return ~crc;
    }
}
