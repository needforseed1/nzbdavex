using System.Text;
using UsenetSharp.Clients;
using UsenetSharp.Exceptions;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class ArticleDrainTests
{
    [Fact]
    public async Task DoesNotWaitForNextCommandAfterFullReadBuffer()
    {
        var pipe = new System.IO.Pipelines.Pipe();
        var data = "head\r\n" + new string('x', 32768 - 11) + "\r\n.\r\n";
        await pipe.Writer.WriteAsync(Encoding.Latin1.GetBytes(data));
        using var reader = UsenetClient.CreateResponseReader(pipe.Reader.AsStream());
        Assert.Equal("head", await reader.ReadLineAsync());
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        await UsenetClient.DrainArticleAsync(reader, deadline, cancel.Token);
        await pipe.Writer.CompleteAsync();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(8192)]
    public async Task DiscardsStuffedDotsAndSplitLinesUntilTheTerminator(int chunk)
    {
        var body = "..\r\n.abc\r\n\r\n" + new string('x', 40000) + ".\r\n..\r\n.\r\n";
        using var reader = new ChunkReader(body, chunk);
        using var deadline = new CancellationTokenSource();
        await UsenetClient.DrainArticleAsync(reader, deadline, CancellationToken.None);
        Assert.Equal(-1, reader.Peek());
    }

    [Theory]
    [InlineData("..\r\n")]
    [InlineData("abc\r\n.\r")]
    [InlineData(".\r\nunexpected\r\n")]
    public async Task DoesNotReuseConnectionAfterIncompleteOrInvalidResponse(string data)
    {
        using var reader = new ChunkReader(data, 8192);
        using var deadline = new CancellationTokenSource();
        await Assert.ThrowsAsync<UsenetProtocolException>(
            () => UsenetClient.DrainArticleAsync(reader, deadline, CancellationToken.None));
    }

    private sealed class ChunkReader(string data, int chunk)
        : StreamReader(new MemoryStream(Encoding.Latin1.GetBytes(data)), Encoding.Latin1)
    {
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(chunk, buffer.Length)], cancellationToken);
    }
}
