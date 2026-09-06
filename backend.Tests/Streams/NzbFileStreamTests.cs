using System.Runtime.CompilerServices;
using System.Text;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Tests.Streams;

public class NzbFileStreamTests
{
    [Fact]
    public async Task DavMultipartReadsAndSeeksRespectVolumeSlicesWithBothReadOverloads()
    {
        var client = new RecoveringSeekClient(256, stallFastBody: false);
        var file = new DavMultipartFile
        {
            Metadata = new()
            {
                FileParts =
                [
                    new() { SegmentIds = ["first"], SegmentIdByteRange = new(0, 256), FilePartByteRange = new(0, 128) },
                    new() { SegmentIds = ["second"], SegmentIdByteRange = new(0, 256), FilePartByteRange = new(0, 128) },
                ],
            },
        };
        await using var stream = new DavMultipartFileStream(file, client, 0, null);
        var buffer = new byte[512];
        Assert.Equal(0, await stream.ReadAsync(Memory<byte>.Empty));
        Assert.Equal(0, client.FastBodyCalls);
        Assert.Equal(128, await stream.ReadAsync(buffer, 1, 256, CancellationToken.None));
        Assert.Equal(0, buffer[0]);
        Assert.All(buffer[1..129], value => Assert.Equal((byte)'A', value));
        Assert.Equal(128, await stream.ReadAsync(buffer.AsMemory()));
        Assert.Equal(0, await stream.ReadAsync(buffer.AsMemory()));
        Assert.Equal(256, stream.Position);
        Assert.Equal(2, client.FastBodyCalls);

        stream.Position = 64;
        Assert.Equal(64, await stream.ReadAsync(buffer.AsMemory()));
        Assert.Equal(128, stream.Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedUnbufferedFetchCanBeRetriedWithoutSkippingTheArticle(bool cancelled)
    {
        var client = new RecoveringSeekClient(256, stallFastBody: false)
        {
            NextBodyFailure = cancelled ? new OperationCanceledException() : new IOException("fetch failed"),
        };
        await using var stream = new UnbufferedMultiSegmentStream(new[] { "segment-1" }, client, 256);

        var failure = await Record.ExceptionAsync(() => stream.ReadAsync(new byte[1]).AsTask());
        Assert.IsType(cancelled ? typeof(OperationCanceledException) : typeof(IOException), failure);
        Assert.Equal(1, await stream.ReadAsync(new byte[1]));
        Assert.Equal(2, client.FastBodyCalls);
    }

    [Fact]
    public async Task MissingArticleDoesNotCompleteAnotherDownloadsAccounting()
    {
        var client = new RecoveringSeekClient(256) { NextBodyFailure = new UsenetArticleNotFoundException("missing") };
        var diagnostics = new PlaybackRequestDiagnostics(Guid.NewGuid(), "/test", "test", null);
        using var context = PlaybackDiagnosticContext.Begin(diagnostics);
        diagnostics.UpstreamOperationStarted(); // A different concurrent download.
        await using var stream = new UnbufferedMultiSegmentStream(new[] { "missing" }, client, 256);

        Assert.Equal(256, await stream.ReadAsync(new byte[256]));
        Assert.Equal(1, diagnostics.CaptureBufferState().InFlightSegments);
        Assert.Equal(0, await stream.ReadAsync(new byte[1]));
        Assert.Equal(1, diagnostics.CaptureBufferState().InFlightSegments);
        await stream.DisposeAsync();
        Assert.Equal(1, diagnostics.CaptureBufferState().InFlightSegments);
    }

    [Fact]
    public async Task TruncatedMultipartFileFailsWithoutReopeningTheSamePart()
    {
        var client = new RecoveringSeekClient(256, stallFastBody: false);
        var file = new MultipartFile
        {
            FileParts = [new() { NzbFile = new() { Subject = "empty" }, ByteRange = new(0, 256) }],
        };
        await using var stream = new MultipartFileStream(file, client);

        await Assert.ThrowsAsync<EndOfStreamException>(() => stream.ReadAsync(new byte[1]).AsTask());
        Assert.Equal(1, client.FileOpenCalls);
    }

    [Fact]
    public async Task MultipartReadsRespectPartBoundariesEvenWhenTheArticleIsLonger()
    {
        var client = new RecoveringSeekClient(256, stallFastBody: false);
        var nzb = new NzbFile { Subject = "part" };
        nzb.Segments.Add(new NzbSegment { MessageId = "segment", Bytes = 256 });
        var file = new MultipartFile
        {
            FileParts =
            [
                new() { NzbFile = nzb, ByteRange = new(0, 128) },
                new() { NzbFile = nzb, ByteRange = new(128, 256) },
            ],
        };
        await using var stream = new MultipartFileStream(file, client);

        Assert.Equal(128, await stream.ReadAsync(new byte[512]));
        Assert.Equal(128, await stream.ReadAsync(new byte[512]));
        Assert.Equal(0, await stream.ReadAsync(new byte[512]));
        Assert.Equal(2, client.FileOpenCalls);
        Assert.Equal(256, stream.Position);
    }

    [Fact]
    public async Task FailedSeekDisposesItsTemporaryReadAheadStream()
    {
        var client = new RecoveringSeekClient(256)
        {
            PipelineFailure = new IOException("seek download failed"),
        };
        await using var stream = new NzbFileStream(["segment-1"], 256, client, 256);
        stream.Position = 64;

        await Assert.ThrowsAsync<IOException>(() => stream.ReadAsync(new byte[1]).AsTask());

        Assert.Equal(1, client.PipelineCalls);
        Assert.True(client.LastPipelineToken.IsCancellationRequested);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task EmptySegmentReadPreservesUnreadData(int bufferedArticles)
    {
        var client = new RecoveringSeekClient(256, stallFastBody: false);
        await using var stream = MultiSegmentStream.Create(
            new[] { "segment-1", "segment-2" }.AsMemory(), client, bufferedArticles,
            512, 256, true, CancellationToken.None);

        Assert.Equal(0, await stream.ReadAsync(Memory<byte>.Empty));
        var buffer = new byte[512];
        await stream.ReadExactlyAsync(buffer);
        Assert.All(buffer, value => Assert.Equal((byte)'A', value));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task CancelledSegmentReadThrowsWithoutConsumingData(int bufferedArticles)
    {
        var client = new RecoveringSeekClient(256, stallFastBody: false);
        await using var stream = MultiSegmentStream.Create(
            new[] { "segment-1" }.AsMemory(), client, bufferedArticles,
            256, 256, true, CancellationToken.None);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => stream.ReadAsync(new byte[1], cts.Token).AsTask());
        Assert.Equal(1, await stream.ReadAsync(new byte[1]));
    }

    [Fact]
    public async Task DisposedFileCannotRestartDownloads()
    {
        var client = new RecoveringSeekClient(256);
        var stream = new NzbFileStream(["segment-1"], 256, client, 256);
        await stream.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => stream.Seek(64, SeekOrigin.Begin));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.ReadAsync(new byte[1]).AsTask());
        Assert.Equal(0, client.PipelineCalls);
        Assert.Equal(0, client.FastBodyCalls);
    }

    [Fact]
    public async Task EmptyFileReadDoesNotStartDownloads()
    {
        var client = new RecoveringSeekClient(256);
        await using var stream = new NzbFileStream(["segment-1"], 256, client, 256);
        stream.Position = 64;

        Assert.Equal(0, await stream.ReadAsync(Memory<byte>.Empty));
        Assert.Equal(0, client.FastBodyCalls);
        Assert.Equal(0, client.PipelineCalls);
    }

    [Fact]
    public async Task FastSeekBodyFailureFallsBackToTheNormalRetryingStream()
    {
        const int segmentSize = 256;
        var client = new RecoveringSeekClient(segmentSize);
        var diagnostics = new PlaybackRequestDiagnostics(
            Guid.NewGuid(),
            "/media/test.mkv",
            "test.mkv",
            requestedRange: "bytes=64-");

        using (PlaybackDiagnosticContext.Begin(diagnostics))
        await using (var stream = new NzbFileStream(
                         ["segment-1"],
                         segmentSize,
                         client,
                         readAheadBytes: segmentSize))
        {
            stream.Position = 64;
            var buffer = new byte[32];

            var read = await stream.ReadAsync(buffer);

            Assert.Equal(buffer.Length, read);
            Assert.All(buffer, value => Assert.Equal((byte)'A', value));
        }

        Assert.Equal(1, client.FastBodyCalls);
        Assert.Equal(1, client.HeaderCalls);
        Assert.Equal(1, client.PipelineCalls);
        Assert.Equal(1, diagnostics.Snapshot().BodyStallRecoveries);
        Assert.Equal(0, diagnostics.Snapshot().ZeroFilledSegments);
    }

    [Theory]
    [InlineData(0L, 768_000L, 0)]
    [InlineData(64L * 1024 * 1024, 1024L * 1024, 64)]
    [InlineData(64L * 1024 * 1024, 768L * 1024, 86)]
    [InlineData(1L, 0L, 1)]
    [InlineData(long.MaxValue, 1L, NzbFileStream.MaxBufferedArticles)]
    public void ReadAheadBytesBecomeABoundedPerFileArticleCapacity(
        long targetBytes,
        long expectedSegmentSize,
        int expectedCapacity)
    {
        Assert.Equal(expectedCapacity,
            NzbFileStream.CalculateBufferedArticleCapacity(targetBytes, expectedSegmentSize));
    }

    private sealed class RecoveringSeekClient(int segmentSize, bool stallFastBody = true) : NntpClient
    {
        private readonly UsenetYencHeader _header = new()
        {
            FileName = "test.bin",
            FileSize = segmentSize,
            LineLength = 128,
            PartNumber = 0,
            TotalParts = 1,
            PartSize = segmentSize,
            PartOffset = 0,
        };

        public int FastBodyCalls { get; private set; }
        public int HeaderCalls { get; private set; }
        public int PipelineCalls { get; private set; }
        public int FileOpenCalls { get; private set; }
        public Exception? NextBodyFailure { get; set; }
        public Exception? PipelineFailure { get; init; }
        public CancellationToken LastPipelineToken { get; private set; }
        public override int PipeliningDepth => 1;

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId,
            CancellationToken cancellationToken)
        {
            FastBodyCalls++;
            if (NextBodyFailure is { } failure)
            {
                NextBodyFailure = null;
                return Task.FromException<UsenetDecodedBodyResponse>(failure);
            }
            return Task.FromResult(new UsenetDecodedBodyResponse
            {
                SegmentId = segmentId,
                ResponseCode = (int)UsenetResponseType.ArticleRetrievedBodyFollows,
                ResponseMessage = "222 body follows",
                Stream = stallFastBody ? new StallingBody(_header) : CompleteBody(segmentSize),
            });
        }

        public override NzbFileStream GetFileStream(NzbFile file, long fileSize, long readAheadBytes)
        {
            // Bound a regression in which a short part gets reopened forever.
            if (++FileOpenCalls > 2) throw new InvalidOperationException("Part reopened repeatedly");
            return base.GetFileStream(file, fileSize, readAheadBytes);
        }

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId,
            Action<ArticleBodyResult>? onConnectionReadyAgain,
            CancellationToken cancellationToken) =>
            DecodedBodyAsync(segmentId, cancellationToken);

        public override Task<UsenetYencHeader> GetYencHeadersAsync(
            string segmentId,
            CancellationToken ct)
        {
            HeaderCalls++;
            return Task.FromResult(_header);
        }

        public override async IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
            IReadOnlyList<string> segmentIds,
            int depth,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            PipelineCalls++;
            LastPipelineToken = cancellationToken;
            if (PipelineFailure is not null) throw PipelineFailure;
            foreach (var segmentId in segmentIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new PipelinedBodyResult
                {
                    SegmentId = segmentId,
                    Found = true,
                    Stream = CompleteBody(segmentSize),
                };
            }
            await Task.CompletedTask;
        }

        private static YencStream CompleteBody(int size)
        {
            var article = new StringBuilder();
            article.Append($"=ybegin line=128 size={size} name=test.bin\r\n");
            for (var remaining = size; remaining > 0; remaining -= 128)
                article.Append(new string('k', Math.Min(128, remaining))).Append("\r\n");
            article.Append($"=yend size={size}\r\n");
            return new YencStream(
                new MemoryStream(Encoding.Latin1.GetBytes(article.ToString())));
        }

        public override Task ConnectAsync(
            string host, int port, bool useSsl, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public override Task<UsenetResponse> AuthenticateAsync(
            string user, string pass, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override Task<UsenetStatResponse> StatAsync(
            SegmentId segmentId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override Task<UsenetHeadResponse> HeadAsync(
            SegmentId segmentId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
            SegmentId segmentId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
            SegmentId segmentId,
            Action<ArticleBodyResult>? onConnectionReadyAgain,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override void Dispose()
        {
        }
    }

    private sealed class StallingBody(UsenetYencHeader header) : YencStream(Stream.Null)
    {
        public override ValueTask<UsenetYencHeader?> GetYencHeadersAsync(
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<UsenetYencHeader?>(header);

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(
                new BodyProgressStalledException(
                    "body stopped",
                    transferredBytes: 32,
                    providerId: "provider-1",
                    providerHost: "news.example"));
    }
}
