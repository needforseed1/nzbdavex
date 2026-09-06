using NzbWebDAV.Database.Models;
using NzbWebDAV.Models;
using NzbWebDAV.Streams;

namespace NzbWebDAV.Tests.Streams;

public class FileStreamContractTests
{
    [Theory]
    [InlineData("nzb")]
    [InlineData("multipart")]
    [InlineData("dav")]
    public void InvalidSeeksPreserveThePreviousPosition(string kind)
    {
        using var stream = Create(kind);
        stream.Seek(5, SeekOrigin.Begin);

        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Seek(-1, SeekOrigin.Begin));
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.Seek(-6, SeekOrigin.Current));
        Assert.Throws<OverflowException>(() => stream.Seek(long.MaxValue, SeekOrigin.Current));
        Assert.Equal(5, stream.Position);
    }

    [Theory]
    [InlineData("nzb")]
    [InlineData("multipart")]
    [InlineData("dav")]
    public async Task CancellationAndDisposalAreRespectedEvenAtEndOfFile(string kind)
    {
        await using var stream = Create(kind);
        stream.Seek(stream.Length, SeekOrigin.Begin);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => stream.ReadAsync(new byte[1], cts.Token).AsTask());
        await stream.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.ReadAsync(new byte[1]).AsTask());
        Assert.Throws<ObjectDisposedException>(() => stream.Seek(0, SeekOrigin.Begin));
    }

    [Fact]
    public async Task LengthLimitedStreamReportsRelativePositionAndStopsAtItsLimit()
    {
        var inner = new MemoryStream([1, 2, 3, 4]) { Position = 1 };
        await using var stream = new LimitedLengthStream(inner, 2);
        Assert.Equal(0, stream.Position);
        var buffer = new byte[4];
        Assert.Equal(2, await stream.ReadAsync(buffer));
        Assert.Equal(2, stream.Position);
        Assert.Equal([2, 3, 0, 0], buffer);
        Assert.Equal(0, await stream.ReadAsync(buffer));
        await stream.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.ReadAsync(buffer).AsTask());
    }

    private static Stream Create(string kind) => kind switch
    {
        "nzb" => new NzbFileStream([], 100, null!, 0),
        "multipart" => new MultipartFileStream(new MultipartFile
        {
            FileParts = [new() { NzbFile = new() { Subject = "test" }, ByteRange = new(0, 100) }],
        }, null!),
        "dav" => new DavMultipartFileStream(new DavMultipartFile
        {
            Metadata = new() { FileParts = [new() { FilePartByteRange = new(0, 100) }] },
        }, null!, 0, null),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}
