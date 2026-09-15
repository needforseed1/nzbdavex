using System.Collections.Concurrent;
using System.Threading.Channels;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Queue.FileProcessors;
using UsenetSharp.Models;
using FileInfo = NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos.GetFileInfosStep.FileInfo;

namespace NzbWebDAV.Tests.Queue;

public class MultipartMkvSizeProbeTests
{
    [Fact]
    public async Task ProbesOverlapWithinBudgetAndRetainVolumeOrderAndKnownSizes()
    {
        var started = Channel.CreateUnbounded<int>();
        var completions = Enumerable.Range(1, 5).ToDictionary(x => x, _ => Signal<long>());
        var active = 0;
        var peak = 0;
        using var client = new ProbeClient(async (file, token) =>
        {
            var count = Interlocked.Increment(ref active);
            int previous;
            do { previous = Volatile.Read(ref peak); }
            while (count > previous && Interlocked.CompareExchange(ref peak, count, previous) != previous);
            var number = int.Parse(file.Subject);
            started.Writer.TryWrite(number);
            try { return await completions[number].Task.WaitAsync(token); }
            finally { Interlocked.Decrement(ref active); }
        });
        var files = new List<FileInfo> { File(5), File(3, 333), File(1), File(4), File(2) };
        var operation = new MultipartMkvProcessor(files, client, CancellationToken.None, 2).ProcessAsync();
        try
        {
            Assert.Equal(1, await Next(started));
            Assert.Equal(2, await Next(started));
            Assert.False(started.Reader.TryRead(out _));
            completions[2].SetResult(200);
            Assert.Equal(4, await Next(started));
            completions[4].SetResult(400);
            Assert.Equal(5, await Next(started));
            completions[5].SetResult(500);
            Assert.False(operation.IsCompleted);
        }
        finally
        {
            foreach (var (number, completion) in completions) completion.TrySetResult(number * 100);
        }
        var result = Assert.IsType<MultipartMkvProcessor.Result>(await operation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, peak);
        Assert.Equal(0, active);
        Assert.Equal([1, 2, 4, 5], client.Requests.Order());
        Assert.Equal(["volume-1", "volume-2", "volume-3", "volume-4", "volume-5"], result.Parts.SelectMany(x => x.SegmentIds));
        Assert.Equal([100L, 200L, 333L, 400L, 500L], result.Parts.Select(x => x.FilePartByteRange.Count));
        Assert.Equal(result.Parts.Select(x => x.FilePartByteRange.Count), result.Parts.Select(x => x.SegmentIdByteRange.Count));
        Assert.Equal("video.mkv", result.Filename);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddDays(1), result.ReleaseDate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureOrCancellationStopsNewProbesAndDrainsActiveProbe(bool cancelCaller)
    {
        using var cancellation = new CancellationTokenSource();
        var siblingStarted = Signal<bool>();
        var fail = Signal<bool>();
        var cleanupStarted = Signal<bool>();
        var allowCleanup = Signal<bool>();
        var cleanedUp = false;
        var failure = new IOException("Size probe failed");
        using var client = new ProbeClient(async (file, token) =>
        {
            if (file.Subject == "1")
            {
                await fail.Task.WaitAsync(token);
                throw failure;
            }
            siblingStarted.TrySetResult(true);
            try { await Task.Delay(Timeout.Infinite, token); return 200; }
            finally
            {
                cleanupStarted.TrySetResult(true);
                await allowCleanup.Task;
                cleanedUp = true;
            }
        });
        var operation = new MultipartMkvProcessor([File(1), File(2), File(3), File(4)], client, cancellation.Token, 2).ProcessAsync();
        try
        {
            await siblingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (cancelCaller) cancellation.Cancel();
            else fail.SetResult(true);
            await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(operation.IsCompleted);
            Assert.False(cleanedUp);
            Assert.Equal([1, 2], client.Requests.Order());
        }
        finally { allowCleanup.TrySetResult(true); }
        if (cancelCaller)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));
        else
            Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5))));
        Assert.True(cleanedUp);
        Assert.Equal([1, 2], client.Requests.Order());
    }

    [Fact]
    public async Task AlreadyCancelledPreparationDoesNotIssueSizeProbes()
    {
        using var client = new ProbeClient((_, _) => throw new InvalidOperationException("Unexpected probe"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new MultipartMkvProcessor([File(1)], client, new CancellationToken(true), 2).ProcessAsync());
        Assert.Empty(client.Requests);
    }

    private static TaskCompletionSource<T> Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task<int> Next(Channel<int> channel) => await channel.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    private static FileInfo File(int number, long? size = null) => new()
    {
        FileName = $"video.mkv.{number:D3}",
        FileSize = size,
        ReleaseDate = DateTimeOffset.UnixEpoch.AddDays(number),
        NzbFile = new NzbFile
        {
            Subject = number.ToString(),
            Segments = { new NzbSegment { MessageId = $"volume-{number}", Bytes = 100 } },
        },
    };

    private sealed class ProbeClient(Func<NzbFile, CancellationToken, Task<long>> probe) : NntpClient
    {
        public ConcurrentQueue<int> Requests { get; } = new();
        public override Task<long> GetFileSizeAsync(NzbFile file, CancellationToken ct)
        {
            Requests.Enqueue(int.Parse(file.Subject));
            return probe(file, ct);
        }
        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public override void Dispose() { }
    }
}
