using System.Runtime.CompilerServices;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Streams;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Tests.Streams;

public class MultiSegmentStreamTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingAFullPlaybackBufferClosesTheUntransferredCachedFile(bool disposeStream)
    {
        var directory = Directory.CreateTempSubdirectory("nzbdav-buffer-cache-test-");
        try
        {
            var source = new BodyClient();
            var cache = new SegmentCacheNntpClient(source, directory.FullName, 1024);
            using var captured = new CapturingPipelineClient(cache);
            foreach (var id in new[] { "first", "second" })
            {
                var body = await cache.DecodedBodyAsync(id, CancellationToken.None);
                await body.Stream.CopyToAsync(Stream.Null);
                await body.Stream.DisposeAsync();
            }

            using var cancellation = new CancellationTokenSource();
            await using var playback = MultiSegmentStream.Create(
                new[] { "first", "second" }, captured,
                bufferedArticleCapacity: 1, readAheadTargetBytes: 1, expectedSegmentSize: 1,
                failFastOnFirstSegment: true, cancellation.Token);
            var untransferred = await captured.SecondFile.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, source.BodyCalls); // Both pipeline results came from disk.

            // No reader drains the one-slot channel. The second file is open,
            // waiting for channel capacity, when playback stops.
            if (disposeStream) await playback.DisposeAsync();
            else await cancellation.CancelAsync();
            await captured.ProducerStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                untransferred.ReadAsync(new byte[1]).AsTask());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class CapturingPipelineClient(INntpClient inner) : WrappingNntpClient(inner)
    {
        public override int PipeliningDepth => 1;
        public TaskCompletionSource<YencStream> SecondFile { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ProducerStopped { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
            IReadOnlyList<string> segmentIds, int depth,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            try
            {
                await foreach (var result in base.DecodedBodiesPipelinedAsync(segmentIds, depth, cancellationToken))
                {
                    if (result.SegmentId == "second") SecondFile.TrySetResult(result.Stream!);
                    yield return result;
                }
            }
            finally { ProducerStopped.TrySetResult(); }
        }
    }

    private sealed class BodyClient() : WrappingNntpClient(null!)
    {
        public int BodyCalls { get; private set; }
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken cancellationToken)
        {
            BodyCalls++;
            return Task.FromResult(new UsenetDecodedBodyResponse
            {
                SegmentId = segmentId,
                ResponseCode = 222,
                ResponseMessage = "222 body",
                Stream = new CachedYencStream(new UsenetYencHeader
                {
                    FileName = "sample.bin", FileSize = 1, LineLength = 128,
                    PartNumber = 1, TotalParts = 1, PartSize = 1, PartOffset = 0,
                }, new MemoryStream(new byte[] { 42 })),
            });
        }

        public override void Dispose() { }
    }
}
