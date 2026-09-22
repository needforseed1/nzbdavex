using System.Runtime.CompilerServices;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Tests.Streams;

public class PlaybackZeroFillTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task UnreadMissingPrefetchDoesNotReportDamagedPlayback(int pipelineDepth)
    {
        var stats = new PlaybackSessionStats();
        var diagnostics = CreateDiagnostics(stats);
        using var context = PlaybackDiagnosticContext.Begin(diagnostics);
        using var client = new ArticleClient(pipelineDepth);
        await using var stream = Open(client, bufferedArticles: 2, "good", "missing");

        // This stub completes every body synchronously; both articles have
        // already been materialized before stream creation returns.
        Assert.Equal(2, client.Fetches);
        Assert.Equal(2, diagnostics.CaptureBufferState().BufferedSegments);
        AssertNoDamage(diagnostics, stats);
        var buffer = new byte[4];
        Assert.Equal(4, await stream.ReadAsync(buffer));
        Assert.Equal(new byte[] { 42, 43, 44, 45 }, buffer);
        await stream.DisposeAsync();
        diagnostics.Complete("completed", "", 0, 0);
        AssertNoDamage(diagnostics, stats);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 0)]
    [InlineData(2, 1)]
    public async Task PartialReadsCountConsumedBytesAndCountEachSegmentOnce(int bufferedArticles, int pipelineDepth)
    {
        var stats = new PlaybackSessionStats();
        var diagnostics = CreateDiagnostics(stats);
        using var context = PlaybackDiagnosticContext.Begin(diagnostics);
        using var client = new ArticleClient(pipelineDepth);
        await using var stream = Open(client, bufferedArticles, "missing", "missing-2");

        Assert.Equal(0, await stream.ReadAsync(Memory<byte>.Empty));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            stream.ReadAsync(new byte[1], cancelled.Token).AsTask());
        AssertNoDamage(diagnostics, stats);

        var buffer = new byte[] { 99, 99 };
        Assert.Equal(2, await stream.ReadAsync(buffer));
        Assert.Equal(new byte[2], buffer);
        AssertDamage(diagnostics, stats, segments: 1, bytes: 2);
        Assert.Equal(2, await stream.ReadAsync(buffer, 0, 2, CancellationToken.None));
        AssertDamage(diagnostics, stats, segments: 1, bytes: 4);
        Assert.Equal(1, await stream.ReadAsync(new byte[1]));
        AssertDamage(diagnostics, stats, segments: 2, bytes: 5);
        await stream.DisposeAsync();
        diagnostics.Complete("completed", "", 0, 0);
        AssertDamage(diagnostics, stats, segments: 2, bytes: 5);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 0)]
    [InlineData(2, 1)]
    public async Task DiscardedSeekPrefixDoesNotCountAsServedDamage(int bufferedArticles, int pipelineDepth)
    {
        var stats = new PlaybackSessionStats();
        var diagnostics = CreateDiagnostics(stats);
        using var context = PlaybackDiagnosticContext.Begin(diagnostics);
        using var client = new ArticleClient(pipelineDepth);
        await using var stream = Open(client, bufferedArticles, "missing");

        await stream.DiscardBytesAsync(2);
        AssertNoDamage(diagnostics, stats);
        await using var destination = new MemoryStream();
        await Copy(stream, destination, diagnostics);

        Assert.Equal(new byte[2], destination.ToArray());
        AssertDamage(diagnostics, stats, segments: 1, bytes: 2);
        Assert.Equal(2, diagnostics.Snapshot().BytesServed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransferCountsDamageOnlyAfterSuccessfulDownstreamWrite(bool failWrite)
    {
        var stats = new PlaybackSessionStats();
        var diagnostics = CreateDiagnostics(stats);
        using var context = PlaybackDiagnosticContext.Begin(diagnostics);
        using var client = new ArticleClient(1);
        await using var stream = Open(client, bufferedArticles: 2, "missing");
        await using var destination = new ControlledDestination(failWrite);
        var copy = Copy(stream, destination, diagnostics);

        await destination.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        AssertNoDamage(diagnostics, stats);
        destination.AllowWrite.TrySetResult();
        if (failWrite)
        {
            await Assert.ThrowsAsync<IOException>(() => copy);
            AssertNoDamage(diagnostics, stats);
            Assert.Equal(0, diagnostics.Snapshot().BytesServed);
        }
        else
        {
            await copy;
            AssertDamage(diagnostics, stats, segments: 1, bytes: 4);
            Assert.Equal(4, diagnostics.Snapshot().BytesServed);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateReadsInCapturedScopeCannotReportAfterTransferEnds(bool commit)
    {
        var allowRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stats = new PlaybackSessionStats();
        var diagnostics = CreateDiagnostics(stats);
        Task read;
        using (var scope = new PlaybackZeroFillScope())
        {
            read = Task.Run(async () =>
            {
                await allowRead.Task;
                await using var stream = new ZeroFilledSegmentStream(4, "missing", diagnostics);
                Assert.Equal(4, await stream.ReadAsync(new byte[4]));
            });
            if (commit) scope.Commit();
        }
        allowRead.TrySetResult();
        await read;
        AssertNoDamage(diagnostics, stats);
    }

    private static PlaybackRequestDiagnostics CreateDiagnostics(PlaybackSessionStats stats) =>
        new(Guid.NewGuid(), "/movie.mkv", "movie.mkv", null, sessionStats: stats);

    private static Stream Open(ArticleClient client, int bufferedArticles, params string[] ids) =>
        MultiSegmentStream.Create(ids, client, bufferedArticles, 8, 4,
            failFastOnFirstSegment: false, CancellationToken.None);

    private static Task Copy(Stream source, Stream destination, PlaybackRequestDiagnostics diagnostics) =>
        PlaybackTransferPump.CopyAsync(source, destination, diagnostics,
            startOffset: 0, endOffset: null, seekSource: false,
            onBytesServed: null, onSourceError: null, CancellationToken.None);

    private static void AssertNoDamage(PlaybackRequestDiagnostics diagnostics, PlaybackSessionStats stats)
    {
        Assert.Equal(0, diagnostics.Snapshot().ZeroFilledSegments);
        Assert.Equal(0, diagnostics.Snapshot().ZeroFilledBytes);
        Assert.Equal(0, stats.Peek(diagnostics.SessionId)?.ZeroFilledSegments ?? 0);
        Assert.Equal(0, stats.Peek(diagnostics.SessionId)?.ZeroFilledBytes ?? 0);
    }

    private static void AssertDamage(
        PlaybackRequestDiagnostics diagnostics, PlaybackSessionStats stats, int segments, long bytes)
    {
        Assert.Equal(segments, diagnostics.Snapshot().ZeroFilledSegments);
        Assert.Equal(bytes, diagnostics.Snapshot().ZeroFilledBytes);
        Assert.Equal(segments, stats.Peek(diagnostics.SessionId)!.ZeroFilledSegments);
        Assert.Equal(bytes, stats.Peek(diagnostics.SessionId)!.ZeroFilledBytes);
    }

    private sealed class ControlledDestination(bool failWrite) : MemoryStream
    {
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteStarted.TrySetResult();
            await AllowWrite.Task.WaitAsync(cancellationToken);
            if (failWrite) throw new IOException("downstream failed");
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class ArticleClient(int pipelineDepth) : WrappingNntpClient(null!)
    {
        public int Fetches { get; private set; }
        public override int PipeliningDepth => pipelineDepth;

        public override Task<UsenetExclusiveConnection> AcquireExclusiveConnectionAsync(
            string segmentId, CancellationToken cancellationToken) => Task.FromResult(default(UsenetExclusiveConnection));

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, UsenetExclusiveConnection connection, CancellationToken cancellationToken) =>
            DecodedBodyAsync(segmentId, cancellationToken);

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, CancellationToken cancellationToken)
        {
            Fetches++;
            if (segmentId.ToString().StartsWith("missing"))
                return Task.FromException<UsenetDecodedBodyResponse>(new UsenetArticleNotFoundException(segmentId));
            return Task.FromResult(new UsenetDecodedBodyResponse
            {
                SegmentId = segmentId, ResponseCode = 222, ResponseMessage = "body", Stream = GoodBody(),
            });
        }

        public override async IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
            IReadOnlyList<string> ids, int depth, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var id in ids)
            {
                Fetches++;
                var found = !id.StartsWith("missing");
                yield return new PipelinedBodyResult { SegmentId = id, Found = found, Stream = found ? GoodBody() : null };
            }
            await Task.CompletedTask;
        }

        private static YencStream GoodBody() => new CachedYencStream(new UsenetYencHeader
        {
            FileName = "movie.mkv", FileSize = 8, PartSize = 4, PartOffset = 0,
            PartNumber = 1, TotalParts = 2, LineLength = 128,
        }, new MemoryStream(new byte[] { 42, 43, 44, 45 }));

        public override void Dispose() { }
    }
}
