using System.Security.Cryptography;
using NzbWebDAV.Models;
using NzbWebDAV.Streams;

namespace NzbWebDAV.Tests.Streams;

public class AesDecoderStreamTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(7, 31)]
    [InlineData(127, 4097)]
    [InlineData(4096, 8192)]
    public async Task DecryptionAndSeeksPreserveBytesAcrossFragmentedReads(int sourceChunk, int readSize)
    {
        var (source, parameters, plain) = Create(10013, sourceChunk);
        await using var stream = new AesDecoderStream(source, parameters);
        using var result = new MemoryStream();
        var buffer = new byte[readSize];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0) result.Write(buffer, 0, read);
        Assert.Equal(plain, result.ToArray());

        foreach (var offset in new[] { 4095, 16, 31, 0, 9999 })
        {
            stream.Seek(offset, SeekOrigin.Begin);
            var expected = plain[offset..Math.Min(plain.Length, offset + readSize)];
            var actual = new byte[expected.Length];
            await stream.ReadExactlyAsync(actual);
            Assert.Equal(expected, actual);
            Assert.Equal(offset + actual.Length, stream.Position);
        }
    }

    [Fact]
    public async Task RelativeSeeksUseThePendingPosition()
    {
        var (source, parameters, plain) = Create(256);
        await using var stream = new AesDecoderStream(source, parameters);
        Assert.Equal(33, stream.Seek(33, SeekOrigin.Begin));
        Assert.Equal(38, stream.Seek(5, SeekOrigin.Current));
        Assert.Equal(35, stream.Seek(-3, SeekOrigin.Current));

        var actual = new byte[20];
        await stream.ReadExactlyAsync(actual);
        Assert.Equal(plain[35..55], actual);
        Assert.Throws<OverflowException>(() => stream.Seek(long.MaxValue, SeekOrigin.Current));
        Assert.Equal(55, stream.Position);
    }

    [Fact]
    public async Task EmptyAndEndOfFileReadsDoNotFetchCiphertext()
    {
        var (source, parameters, _) = Create(256);
        await using var stream = new AesDecoderStream(source, parameters);
        stream.Seek(33, SeekOrigin.Begin);
        Assert.Equal(0, await stream.ReadAsync(Memory<byte>.Empty));
        stream.Seek(0, SeekOrigin.End);
        Assert.Equal(0, await stream.ReadAsync(new byte[1]));
        Assert.Equal(0, source.ReadCalls);
        Assert.Equal(0, source.SeekCalls);
    }

    [Fact]
    public async Task AFailedDeferredSeekCanBeRetriedAtTheRequestedPosition()
    {
        var (source, parameters, plain) = Create(256);
        await using var stream = new AesDecoderStream(source, parameters);
        stream.Seek(33, SeekOrigin.Begin);
        source.NextReadFailure = new OperationCanceledException();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.ReadAsync(new byte[1]).AsTask());
        Assert.Equal(33, stream.Position);

        var actual = new byte[20];
        await stream.ReadExactlyAsync(actual);
        Assert.Equal(plain[33..53], actual);
    }

    [Fact]
    public async Task CancellationAndDisposalAreRespectedWhenPlaintextIsBuffered()
    {
        var (source, parameters, _) = Create(256);
        await using var stream = new AesDecoderStream(source, parameters);
        Assert.Equal(1, await stream.ReadAsync(new byte[1]));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => stream.ReadAsync(new byte[1], cancelled.Token).AsTask());
        Assert.Equal(1, stream.Position);
        await stream.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.ReadAsync(new byte[1]).AsTask());
        Assert.Throws<ObjectDisposedException>(() => stream.Seek(0, SeekOrigin.Begin));
    }

    [Fact]
    public async Task TruncatedCiphertextFailsInsteadOfReportingSuccessfulEndOfFile()
    {
        var (source, parameters, _) = Create(256);
        source.SetLength(240);
        await using var stream = new AesDecoderStream(source, parameters);
        await Assert.ThrowsAsync<EndOfStreamException>(() => stream.CopyToAsync(Stream.Null));
    }

    [Fact]
    public async Task SequentialPlaybackDecryptsWholeBuffersPerSourceRead()
    {
        var (source, parameters, plain) = Create(64 * 1024);
        await using var stream = new AesDecoderStream(source, parameters);
        var actual = new byte[plain.Length];
        await stream.ReadExactlyAsync(actual);
        Assert.Equal(plain, actual);
        Assert.InRange(source.ReadCalls, 1, 16);
    }

    private static (TrackingStream Source, AesParams Parameters, byte[] Plain) Create(
        int decodedSize, int sourceChunk = int.MaxValue)
    {
        var plain = Enumerable.Range(0, decodedSize).Select(i => (byte)(i * 31 + i / 256)).ToArray();
        var padded = new byte[(decodedSize + 15) / 16 * 16];
        plain.CopyTo(padded, 0);
        var parameters = new AesParams
        {
            Key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(),
            Iv = Enumerable.Range(0, 16).Select(i => (byte)(i * 3)).ToArray(),
            DecodedSize = decodedSize,
        };
        using var aes = Aes.Create();
        aes.Key = parameters.Key;
        var cipher = aes.EncryptCbc(padded, parameters.Iv, PaddingMode.None);
        return (new TrackingStream(cipher, sourceChunk), parameters, plain);
    }

    private sealed class TrackingStream(byte[] contents, int chunkSize) : MemoryStream(contents)
    {
        public int ReadCalls { get; private set; }
        public int SeekCalls { get; private set; }
        public Exception? NextReadFailure { get; set; }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            ReadCalls++;
            if (NextReadFailure is { } failure)
            {
                NextReadFailure = null;
                return Task.FromException<int>(failure);
            }
            return base.ReadAsync(buffer, offset, Math.Min(count, chunkSize), ct);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            SeekCalls++;
            return base.Seek(offset, origin);
        }
    }
}
