using NzbWebDAV.Database.Models;
using NzbWebDAV.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Queue.FileProcessors;

namespace NzbWebDAV.Queue.NestedRarExpansion;

internal sealed record OuterFragment(
    NzbFile NzbFile,
    long OuterPartSize,
    LongRange OuterByteRange,
    LongRange VirtualByteRange);

internal static class NestedRarRangeMapper
{
    public static OuterFragment[] BuildOuterFragments(
        IReadOnlyList<RarProcessor.StoredFileSegment> orderedOuterSegments)
    {
        if (orderedOuterSegments.Count == 0)
            throw new InvalidDataException("Outer fragment list cannot be empty.");

        var fragments = new OuterFragment[orderedOuterSegments.Count];
        long virtualOffset = 0;
        for (var i = 0; i < orderedOuterSegments.Count; i++)
        {
            var seg = orderedOuterSegments[i];
            if (seg.PartSize <= 0)
                throw new InvalidDataException($"Outer RAR part size must be positive (got {seg.PartSize}).");
            if (seg.ByteRangeWithinPart.StartInclusive < 0 ||
                seg.ByteRangeWithinPart.Count < 0 ||
                seg.ByteRangeWithinPart.EndExclusive > seg.PartSize)
            {
                throw new InvalidDataException(
                    $"Outer fragment byte range [{seg.ByteRangeWithinPart.StartInclusive}, {seg.ByteRangeWithinPart.EndExclusive}) " +
                    $"exceeds outer part size {seg.PartSize}.");
            }

            var length = seg.ByteRangeWithinPart.Count;
            var nextVirtualOffset = checked(virtualOffset + length);
            fragments[i] = new OuterFragment(
                seg.NzbFile,
                seg.PartSize,
                seg.ByteRangeWithinPart,
                new LongRange(virtualOffset, nextVirtualOffset));
            virtualOffset = nextVirtualOffset;
        }

        return fragments;
    }

    public static List<DavMultipartFile.FilePart> MapInnerRangeToOuterFileParts(
        IReadOnlyList<OuterFragment> outerFragments,
        LongRange innerRange)
    {
        if (innerRange.StartInclusive < 0 || innerRange.EndExclusive < innerRange.StartInclusive)
            throw new InvalidDataException(
                $"Invalid inner payload range [{innerRange.StartInclusive}, {innerRange.EndExclusive}).");

        var expectedLength = innerRange.Count;
        if (expectedLength == 0)
            return [];

        if (outerFragments.Count == 0)
            throw new InvalidDataException("Cannot map non-empty inner range with zero outer fragments.");

        var virtualLength = outerFragments[^1].VirtualByteRange.EndExclusive;
        if (innerRange.EndExclusive > virtualLength)
            throw new InvalidDataException(
                $"Inner payload range [{innerRange.StartInclusive}, {innerRange.EndExclusive}) " +
                $"exceeds assembled inner volume length {virtualLength}.");

        var result = new List<DavMultipartFile.FilePart>();
        long mappedLength = 0;

        foreach (var fragment in outerFragments)
        {
            if (fragment.VirtualByteRange.EndExclusive <= innerRange.StartInclusive)
                continue;
            if (fragment.VirtualByteRange.StartInclusive >= innerRange.EndExclusive)
                break;

            var overlapStart = Math.Max(innerRange.StartInclusive, fragment.VirtualByteRange.StartInclusive);
            var overlapEnd = Math.Min(innerRange.EndExclusive, fragment.VirtualByteRange.EndExclusive);
            if (overlapEnd <= overlapStart)
                continue;

            var deltaStart = checked(overlapStart - fragment.VirtualByteRange.StartInclusive);
            var overlapLen = checked(overlapEnd - overlapStart);
            var translatedStart = checked(fragment.OuterByteRange.StartInclusive + deltaStart);
            var translatedEnd = checked(translatedStart + overlapLen);

            if (translatedStart < 0 || translatedEnd > fragment.OuterPartSize)
            {
                throw new InvalidDataException(
                    $"Translated outer byte range [{translatedStart}, {translatedEnd}) " +
                    $"exceeds outer part size {fragment.OuterPartSize}.");
            }

            result.Add(new DavMultipartFile.FilePart
            {
                SegmentIds = fragment.NzbFile.GetSegmentIds(),
                SegmentIdByteRange = LongRange.FromStartAndSize(0, fragment.OuterPartSize),
                FilePartByteRange = new LongRange(translatedStart, translatedEnd),
            });

            mappedLength = checked(mappedLength + overlapLen);
        }

        if (mappedLength != expectedLength)
        {
            throw new InvalidDataException(
                $"Mapped nested RAR range length {mappedLength} does not match expected length {expectedLength}.");
        }

        return result;
    }
}
