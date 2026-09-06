using NzbWebDAV.Streams;

namespace NzbWebDAV.Tests.Streams;

public class CombinedStreamTests
{
    [Fact]
    public async Task EndOfStreamRemainsReadableAfterDisposingTheLastPart()
    {
        await using var stream = new CombinedStream(
            [Task.FromResult<Stream>(new MemoryStream([1, 2])),
             Task.FromResult<Stream>(new MemoryStream([3]))]);
        var buffer = new byte[4];

        Assert.Equal(2, await stream.ReadAsync(buffer));
        Assert.Equal(1, await stream.ReadAsync(buffer));
        Assert.Equal(0, await stream.ReadAsync(buffer));
        Assert.Equal(0, await stream.ReadAsync(buffer));
        Assert.Equal(3, stream.Position);
    }

    [Fact]
    public async Task CancelledReadDoesNotLookLikeEndOfStream()
    {
        await using var stream = new CombinedStream([Task.FromResult<Stream>(new MemoryStream([1]))]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => stream.ReadAsync(new byte[1], cts.Token).AsTask());
        Assert.Equal(1, await stream.ReadAsync(new byte[1]));
    }

    [Fact]
    public async Task DisposedStreamCannotStartAnUnopenedPart()
    {
        var opened = false;
        IEnumerable<Task<Stream>> Parts()
        {
            opened = true;
            yield return Task.FromResult<Stream>(new MemoryStream([1]));
        }
        var stream = new CombinedStream(Parts());
        await stream.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.ReadAsync(new byte[1]).AsTask());
        Assert.False(opened);
    }
}
