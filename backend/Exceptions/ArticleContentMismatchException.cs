namespace NzbWebDAV.Exceptions;

public sealed class ArticleContentMismatchException(string segmentId, long volumeSize, int segmentCount)
    : SeekPositionNotFoundException("No provider returned a matching first article for the archive volume.")
{
    public string SegmentId { get; } = segmentId;
    public long VolumeSize { get; } = volumeSize;
    public int SegmentCount { get; } = segmentCount;
}
