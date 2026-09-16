namespace NzbWebDAV.Models.Nzb;

public class NzbSegment
{
    public int? Number { get; init; }
    public required long Bytes { get; init; }
    public required string MessageId { get; init; }
}
