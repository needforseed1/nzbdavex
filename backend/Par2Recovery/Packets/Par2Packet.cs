using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace NzbWebDAV.Par2Recovery.Packets;

public class Par2Packet(Par2PacketHeader header)
{
    public Par2PacketHeader Header { get; protected set; } = header;
    protected virtual bool ParsesBody => false;
    protected virtual int MinimumBodyLength => 0;

    public async Task<bool> ReadAsync(Stream stream, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var headerSize = (ulong)Marshal.SizeOf<Par2PacketHeader>();
        if (Header.PacketLength < headerSize || Header.PacketLength % 4 != 0)
            throw new InvalidDataException("Invalid PAR2 packet length.");
        var bodyLength = Header.PacketLength - headerSize;
        var remaining = stream.Length - stream.Position;
        if (remaining < 0 || bodyLength > (ulong)remaining || bodyLength < (ulong)MinimumBodyLength)
            throw new InvalidDataException("PAR2 packet body exceeds available bounds or is too short.");

        if (ParsesBody)
        {
            if (bodyLength > (ulong)Array.MaxLength)
                throw new InvalidDataException("PAR2 descriptor is too large.");
            var body = new byte[(int)bodyLength];
            await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
            // PAR2 covers the recovery set ID, packet type and body. A damaged
            // descriptor must never be used to reject a good media article.
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            digest.AppendData(Header.RecoverySetID);
            digest.AppendData(Header.PacketType);
            digest.AppendData(body);
            if (!digest.GetHashAndReset().AsSpan().SequenceEqual(Header.PacketHash))
                return false;
            ParseBody(body);
            return true;
        }

        // Only known local streams have cheap seeks. A provider-backed seek can
        // add article-position probes, so consume those bodies sequentially with
        // fixed memory instead of allocating the (potentially huge) packet.
        if (stream is MemoryStream or FileStream)
        {
            stream.Seek((long)bodyLength, SeekOrigin.Current);
            return true;
        }
        if (bodyLength == 0) return true;
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (bodyLength > 0)
            {
                var count = (int)Math.Min(bodyLength, 64 * 1024UL);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                bodyLength -= (ulong)count;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        return true;
    }

    protected virtual void ParseBody(byte[] body) { }
}
