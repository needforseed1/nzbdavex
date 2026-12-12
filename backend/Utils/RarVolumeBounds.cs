using NzbWebDAV.Clients.Usenet;

namespace NzbWebDAV.Utils;

internal static class RarVolumeBounds
{
    internal static long ExpectedPackedSize(long decodedSize, bool encrypted)
    {
        if (decodedSize < 0 || (encrypted && decodedSize > long.MaxValue - 15))
            throw new InvalidDataException("Invalid RAR file length.");
        return encrypted ? (decodedSize + 15) / 16 * 16 : decodedSize;
    }

    // RAR payload ranges are independent of the backing volume's size. Old
    // imports may have saved a single article's bogus yEnc total as that size.
    // Repair only a proven containment violation; never widen the payload.
    internal static async ValueTask<long> EnsureContainsPayloadAsync(
        string[] segmentIds, long storedSize, long payloadEnd, INntpClient client, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (storedSize >= payloadEnd) return storedSize;
        if (payloadEnd <= 0 || segmentIds.Length == 0)
            throw new InvalidDataException("RAR payload has invalid volume bounds.");

        var last = await client.GetYencHeadersAsync(segmentIds[^1], ct).ConfigureAwait(false);
        // Use decoded part coordinates, not FileSize: total-size declarations
        // can disagree across otherwise valid, contiguous articles.
        if (last.PartOffset < 0 || last.PartSize <= 0 || last.PartOffset > long.MaxValue - last.PartSize)
            throw new InvalidDataException("RAR final article has invalid byte bounds.");
        var volumeEnd = last.PartOffset + last.PartSize;
        if (volumeEnd < payloadEnd)
            throw new InvalidDataException("RAR payload extends beyond the final article.");
        return volumeEnd;
    }
}
