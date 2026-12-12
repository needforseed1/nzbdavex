using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using NzbWebDAV.Par2Recovery.Packets;
using Serilog;

namespace NzbWebDAV.Par2Recovery
{
    public class Par2
    {
        internal static readonly Regex ParVolume = new(
            @"^.+\.vol[0-9]{1,10}[+-][0-9]{1,10}\.par2$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
        );

        internal static bool IsRecoveryVolumeFileName(string fileName)
        {
            return !string.IsNullOrWhiteSpace(fileName) &&
                   ParVolume.IsMatch(Path.GetFileName(fileName));
        }

        private const string Par2PacketHeaderMagic = "PAR2\0PKT";

        public static async IAsyncEnumerable<FileDesc> ReadFileDescriptions
        (
            Stream stream,
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            ct.ThrowIfCancellationRequested();
            Par2Packet? packet = null;
            while (stream.Position < stream.Length)
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    packet = await ReadPacketAsync(stream, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
                {
                    Log.Warning($"Failed to read par2 packet: {e.Message}");
                    yield break;
                }

                if (packet is FileDesc newFile)
                {
                    yield return newFile;
                }
            }
        }

        private static async Task<Par2Packet?> ReadPacketAsync(Stream stream, CancellationToken ct)
        {
            // Read a Packet Header.
            var header = await ReadStructAsync<Par2PacketHeader>(stream, ct).ConfigureAwait(false);

            // Test if the magic constant matches.
            var magic = Encoding.ASCII.GetString(header.Magic);
            if (!Par2PacketHeaderMagic.Equals(magic))
                throw new InvalidDataException("Invalid Magic Constant");

            // Determine which type of packet we have.
            var packetType = Encoding.ASCII.GetString(header.PacketType);
            Par2Packet result;
            switch (packetType)
            {
                case FileDesc.PacketType:
                    result = new FileDesc(header);
                    break;
                default:
                    result = new Par2Packet(header);
                    break;
            }

            // Let the packet type parse more of the stream as needed.
            if (!await result.ReadAsync(stream, ct).ConfigureAwait(false))
            {
                Log.Warning("Ignoring PAR2 descriptor with invalid packet checksum");
                return null;
            }

            return result;
        }

        /// <summary>
        /// Read a struct as binary from a stream.
        /// </summary>
        /// <typeparam name="T">The struct to read.</typeparam>
        /// <param name="stream">The stream to read from.</param>
        /// <returns>The struct with values read from the stream.</returns>
        private static async Task<T> ReadStructAsync<T>(Stream stream, CancellationToken ct) where T : struct
        {
            var size = Marshal.SizeOf<T>();
            var buffer = new byte[size];
            await stream.ReadExactlyAsync(buffer.AsMemory(0, size), ct).ConfigureAwait(false);
            var pinnedBuffer = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                var structure = Marshal.PtrToStructure<T>(pinnedBuffer.AddrOfPinnedObject());
                return structure;
            }
            finally
            {
                pinnedBuffer.Free();
            }
        }

        public static bool HasPar2MagicBytes(ReadOnlySpan<byte> bytes) =>
            bytes.Length >= 64 && bytes.StartsWith("PAR2\0PKT"u8);

        // The first header is just a hint for bounding provider reads. Each
        // descriptor is independently checksummed before it can be used.
        internal static Guid GetRecoverySetId(ReadOnlySpan<byte> header) => new(header[32..48]);
    }
}
