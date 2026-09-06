using NzbWebDAV.Streams;

namespace NzbWebDAV.Tests.Streams;

public class CancellableStreamTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task EitherTokenCanCancelAnOperationInProgress(bool cancelBoundToken, bool flush)
    {
        using var bound = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        await using var inner = new PendingOperationStream();
        await using var stream = new CancellableStream(inner, bound.Token);
        var operation = flush ? stream.FlushAsync(caller.Token)
            : stream.ReadAsync(new byte[1], caller.Token).AsTask();

        (cancelBoundToken ? bound : caller).Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => operation.WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            bound.Cancel();
            caller.Cancel();
        }
    }

    [Fact]
    public async Task BoundTokenCancelsReadWhenCallerPassesNone()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await using var inner = new TokenObservingStream();
        await using var stream = new CancellableStream(inner, cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            stream.ReadAsync(new byte[1], CancellationToken.None).AsTask());
        Assert.Equal(cts.Token, inner.ObservedToken);
    }

    private sealed class TokenObservingStream : MemoryStream
    {
        public CancellationToken ObservedToken { get; private set; }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ObservedToken = cancellationToken;
            return cancellationToken.IsCancellationRequested
                ? ValueTask.FromCanceled<int>(cancellationToken)
                : ValueTask.FromResult(0);
        }
    }

    private sealed class PendingOperationStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken);
    }
}
