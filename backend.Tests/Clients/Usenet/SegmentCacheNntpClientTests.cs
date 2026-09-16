using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Streams;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class SegmentCacheNntpClientTests
{
    private static readonly byte[] Payload = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();

    [Fact]
    public async Task EmptyReadDoesNotPublishAnArticleBeforeItsActualEndOfStream()
    {
        var directory = Directory.CreateTempSubdirectory("nzbdav-segment-cache-test-");
        try
        {
            using var source = new TestClient();
            using var cache = new SegmentCacheNntpClient(source, directory.FullName, 1024);
            var response = await cache.DecodedBodyAsync("article", CancellationToken.None);
            await response.Stream.ReadExactlyAsync(new byte[Payload.Length]);
            Assert.Equal(0, await response.Stream.ReadAsync(Memory<byte>.Empty));
            await response.Stream.DisposeAsync();

            Assert.Equal(Payload, await ReadCachedAsync(cache));
            Assert.Equal(2, source.BodyCalls);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DisposingAWrittenBodyTwicePreservesTheCachedArticle()
    {
        var directory = Directory.CreateTempSubdirectory("nzbdav-segment-cache-test-");
        try
        {
            using var source = new TestClient();
            using var cache = new SegmentCacheNntpClient(source, directory.FullName, 1024);
            var response = await cache.DecodedBodyAsync("article", CancellationToken.None);
            await response.Stream.CopyToAsync(Stream.Null);
            await response.Stream.DisposeAsync();
            response.Stream.Dispose();

            Assert.Equal(Payload, await ReadCachedAsync(cache));
            Assert.Equal(1, source.BodyCalls);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FailedCompetingWriterPreservesAnAlreadyPublishedCacheEntry()
    {
        var directory = Directory.CreateTempSubdirectory("nzbdav-segment-cache-test-");
        try
        {
            using var source = new TestClient();
            using var cache = new SegmentCacheNntpClient(source, directory.FullName, 1024);
            var first = await cache.DecodedBodyAsync("article", CancellationToken.None);
            var competing = await cache.DecodedBodyAsync("article", CancellationToken.None);
            await first.Stream.CopyToAsync(Stream.Null);
            await competing.Stream.CopyToAsync(Stream.Null);
            await first.Stream.DisposeAsync();
            // Reproduce a failed temp-file publication after the other download
            // has already installed this article's valid blob and sidecar.
            File.Delete(Assert.Single(Directory.GetFiles(directory.FullName, "*.tmp", SearchOption.AllDirectories)));
            await competing.Stream.DisposeAsync();

            Assert.Equal(Payload, await ReadCachedAsync(cache));
            Assert.Equal(2, source.BodyCalls);
            Assert.Empty(Directory.GetFiles(directory.FullName, "*.tmp", SearchOption.AllDirectories));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("unrelated-folder")]
    [InlineData("AB")]
    public void SharedDirectoryIsRejectedWithoutDeletingOrIndexingUnrelatedFiles(string nestedName)
    {
        using var directory = new TestDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, nestedName));
        var files = new[]
        {
            Path.Combine(directory.Path, "unrelated.tmp"),
            Path.Combine(directory.Path, "unrelated.txt"),
            Path.Combine(directory.Path, nestedName, "unrelated.tmp"),
        };
        foreach (var file in files) File.WriteAllText(file, "unrelated contents");
        using var source = new TestClient();

        Assert.Throws<IOException>(() => new SegmentCacheNntpClient(source, directory.Path, 1));

        foreach (var file in files) Assert.Equal("unrelated contents", File.ReadAllText(file));
        Assert.False(File.Exists(Path.Combine(directory.Path, ".nzbdav-segment-cache")));
    }

    [Fact]
    public void SharedFilesInsideACacheShapedDirectoryArePreserved()
    {
        using var directory = new TestDirectory();
        var hash = Hash("article");
        var shard = Directory.CreateDirectory(Path.Combine(directory.Path, hash[..2]));
        var blob = Path.Combine(shard.FullName, hash);
        File.WriteAllText(blob, "unrelated contents without a yEnc sidecar");
        using var source = new TestClient();

        Assert.ThrowsAny<IOException>(() => new SegmentCacheNntpClient(source, directory.Path, 1));

        Assert.Equal("unrelated contents without a yEnc sidecar", File.ReadAllText(blob));
        Assert.False(File.Exists(Path.Combine(directory.Path, ".nzbdav-segment-cache")));
    }

    [Fact]
    public void SymbolicLinkShardCannotExposeAnotherDirectoryToCacheCleanup()
    {
        if (OperatingSystem.IsWindows()) return;
        using var directory = new TestDirectory();
        using var unrelated = new TestDirectory();
        var unrelatedFile = Path.Combine(unrelated.Path, "unrelated.tmp");
        File.WriteAllText(unrelatedFile, "unrelated contents");
        Directory.CreateSymbolicLink(Path.Combine(directory.Path, "AB"), unrelated.Path);
        using var source = new TestClient();

        Assert.Throws<IOException>(() => new SegmentCacheNntpClient(source, directory.Path, 1));

        Assert.Equal("unrelated contents", File.ReadAllText(unrelatedFile));
        Assert.False(File.Exists(Path.Combine(directory.Path, ".nzbdav-segment-cache")));
    }

    [Fact]
    public async Task ValidLegacyCacheRemainsReadableWithoutDownloadingAgain()
    {
        using var directory = new TestDirectory();
        using (var initial = new SegmentCacheNntpClient(new TestClient(), directory.Path, 1024))
            Assert.Equal(Payload, await ReadCachedAsync(initial));
        // Legacy installations had this same shard/blob/sidecar layout, without
        // an ownership marker. Recognize the complete valid format on upgrade.
        File.Delete(Path.Combine(directory.Path, ".nzbdav-segment-cache"));
        File.Delete(Path.Combine(directory.Path, SegmentCacheDirectoryLease.LockFileName));
        using var source = new TestClient();
        using var reopened = new SegmentCacheNntpClient(source, directory.Path, 1024);

        Assert.Equal(Payload, await ReadCachedAsync(reopened));
        Assert.Equal(0, source.BodyCalls);
        Assert.True(File.Exists(Path.Combine(directory.Path, ".nzbdav-segment-cache")));
    }

    [Fact]
    public async Task ReloadPreservesTemporaryFilesOwnedByAnActiveWriter()
    {
        using var directory = new TestDirectory();
        using var source = new TestClient();
        using var initial = new SegmentCacheNntpClient(source, directory.Path, 1024);
        var response = await initial.DecodedBodyAsync("article", CancellationToken.None);
        await response.Stream.CopyToAsync(Stream.Null);
        var temporary = Assert.Single(Directory.GetFiles(directory.Path, "*.tmp", SearchOption.AllDirectories));

        using var reopened = new SegmentCacheNntpClient(new TestClient(), directory.Path, 1024);

        Assert.True(File.Exists(temporary));
        await response.Stream.DisposeAsync();
        Assert.Equal(Payload, await ReadCachedAsync(initial));
        Assert.Equal(1, source.BodyCalls);
    }

    [Fact]
    public void ReopeningAnOwnedCacheRemovesAbandonedPayloadAndSidecarTemporaries()
    {
        using var directory = new TestDirectory();
        using (var initial = new SegmentCacheNntpClient(new TestClient(), directory.Path, 1024)) { }
        var hash = Hash("abandoned");
        var shard = Directory.CreateDirectory(Path.Combine(directory.Path, hash[..2]));
        var abandoned = Path.Combine(shard.FullName, hash + "." + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(abandoned, "abandoned decoded bytes");
        File.WriteAllText(abandoned + ".h.tmp", "abandoned header bytes");

        using var reopened = new SegmentCacheNntpClient(new TestClient(), directory.Path, 1024);

        Assert.False(File.Exists(abandoned));
        Assert.False(File.Exists(abandoned + ".h.tmp"));
    }

    [Fact]
    public async Task WriterRetainsTheProcessDirectoryLeaseUntilItsStreamIsDisposed()
    {
        using var directory = new TestDirectory();
        var cache = new SegmentCacheNntpClient(new TestClient(), directory.Path, 1024);
        var response = await cache.DecodedBodyAsync("article", CancellationToken.None);
        await response.Stream.ReadExactlyAsync(new byte[1]);
        cache.Dispose();
        var lockPath = Path.Combine(directory.Path, SegmentCacheDirectoryLease.LockFileName);
        Assert.Throws<IOException>(() => new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None));

        await response.Stream.DisposeAsync();

        using var independentLease = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task WriterRemovingAnOwnedTemporaryDuringReloadDoesNotDisableTheCache()
    {
        using var directory = new TestDirectory();
        using (var initial = new SegmentCacheNntpClient(new TestClient(), directory.Path, 1024))
            await ReadCachedAsync(initial);
        var hash = Hash("article");
        var temporary = Path.Combine(directory.Path, hash[..2], hash + "." + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(temporary, "writer is cancelling");
        using var source = new TestClient();
        using var reopened = new SegmentCacheNntpClient(source, directory.Path, 1024,
            path => { File.Delete(path); return true; },
            beforeCacheFileValidation: path =>
            {
                if (path == temporary) File.Delete(path);
            });

        Assert.False(File.Exists(temporary));
        Assert.Equal(Payload, await ReadCachedAsync(reopened));
        Assert.Equal(0, source.BodyCalls);
    }

    [Fact]
    public async Task PipelinedBodiesReuseMixedCacheHitsAndOnlyBatchConsecutiveMissesInOrder()
    {
        using var directory = new TestDirectory();
        using var source = new TestClient();
        using var cache = new SegmentCacheNntpClient(source, directory.Path, 1024);
        await ReadCachedAsync(cache, "b");
        await ReadCachedAsync(cache, "e");
        string[] ids = ["a", "b", "c", "d", "e", "f"];

        Assert.Equal(ids, await ReadPipelineAsync(cache, ids));
        Assert.Equal(3, source.PipelineBatches.Count);
        Assert.Equal(["a"], source.PipelineBatches[0]);
        Assert.Equal(["c", "d"], source.PipelineBatches[1]);
        Assert.Equal(["f"], source.PipelineBatches[2]);
        Assert.Equal(2, source.BodyCalls);

        Assert.Equal(ids, await ReadPipelineAsync(cache, ids));
        Assert.Equal(3, source.PipelineBatches.Count);
        Assert.Equal(3, source.DisposedPipelines);
    }

    [Fact]
    public async Task PipelinedAttributionChecksBypassCacheReadsAndWrites()
    {
        using var directory = new TestDirectory();
        using var source = new TestClient();
        using var cache = new SegmentCacheNntpClient(source, directory.Path, 1024);
        await ReadCachedAsync(cache, "a");
        var previous = MultiProviderNntpClient.AttributionContext.Value;
        MultiProviderNntpClient.AttributionContext.Value = new MultiProviderNntpClient.ResponderAttribution();
        try
        {
            Assert.Equal(["a", "b"], await ReadPipelineAsync(cache, ["a", "b"]));
        }
        finally
        {
            MultiProviderNntpClient.AttributionContext.Value = previous;
        }

        Assert.Equal(["a", "b"], Assert.Single(source.PipelineBatches));
        await ReadCachedAsync(cache, "b");
        Assert.Equal(2, source.BodyCalls);
    }

    [Fact]
    public async Task MissingPipelinedBodiesRemainMissingAndAreNeverCached()
    {
        using var directory = new TestDirectory();
        using var source = new TestClient { MissingSegment = "missing" };
        using var cache = new SegmentCacheNntpClient(source, directory.Path, 1024);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var results = new List<PipelinedBodyResult>();
            await foreach (var result in cache.DecodedBodiesPipelinedAsync(["missing"], 8, CancellationToken.None))
                results.Add(result);
            var missing = Assert.Single(results);
            Assert.False(missing.Found);
            Assert.Null(missing.Stream);
        }

        Assert.Equal(2, source.PipelineBatches.Count);
    }

    [Fact]
    public async Task PipelinedBodiesCanBeConsumedAfterAdvancingAndDisposingTheEnumerator()
    {
        using var directory = new TestDirectory();
        using var source = new TestClient();
        using var cache = new SegmentCacheNntpClient(source, directory.Path, 1024);
        var enumerator = cache.DecodedBodiesPipelinedAsync(["a", "b"], 8, CancellationToken.None).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        var first = enumerator.Current.Stream!;
        Assert.True(await enumerator.MoveNextAsync());
        var second = enumerator.Current.Stream!;
        await enumerator.DisposeAsync();

        Assert.Equal(PayloadFor("a"), await ReadBodyAsync(first));
        Assert.Equal(PayloadFor("b"), await ReadBodyAsync(second));
        Assert.Equal(["a", "b"], await ReadPipelineAsync(cache, ["a", "b"]));
        Assert.Single(source.PipelineBatches);
        Assert.Equal(1, source.DisposedPipelines);
    }

    [Fact]
    public async Task AbandonedPartialPipelineBodyIsDisposedWithoutPublishingIt()
    {
        using var directory = new TestDirectory();
        using var source = new TestClient();
        using var cache = new SegmentCacheNntpClient(source, directory.Path, 1024);
        await using (var enumerator = cache.DecodedBodiesPipelinedAsync(["a", "b"], 8, CancellationToken.None)
                         .GetAsyncEnumerator())
        {
            Assert.True(await enumerator.MoveNextAsync());
            await using var stream = enumerator.Current.Stream!;
            Assert.Equal(1, await stream.ReadAsync(new byte[1]));
        }

        Assert.True(Assert.Single(source.CreatedStreams).Disposed);
        Assert.Equal(1, source.DisposedPipelines);
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal(PayloadFor("a"), await ReadCachedAsync(cache, "a"));
        Assert.Equal(1, source.BodyCalls);
    }

    [Fact]
    public async Task CancelledCachedPipelineDoesNotStartDownloadsOrReturnCachedBodies()
    {
        using var directory = new TestDirectory();
        using var source = new TestClient();
        using var cache = new SegmentCacheNntpClient(source, directory.Path, 1024);
        await ReadCachedAsync(cache, "a");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await using var enumerator = cache.DecodedBodiesPipelinedAsync(["a", "b"], 8, cancellation.Token)
            .GetAsyncEnumerator();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enumerator.MoveNextAsync().AsTask());
        Assert.Empty(source.PipelineBatches);
        Assert.Equal(1, source.BodyCalls);
    }

    [Fact]
    public async Task CancellationWhileWrappingPipelineHeadersDisposesUnreturnedBodyAndPipeline()
    {
        using var directory = new TestDirectory();
        using var cancellation = new CancellationTokenSource();
        using var source = new TestClient { BeforeHeaders = cancellation.Cancel };
        using var cache = new SegmentCacheNntpClient(source, directory.Path, 1024);
        await using var enumerator = cache.DecodedBodiesPipelinedAsync(["a", "b"], 8, cancellation.Token)
            .GetAsyncEnumerator();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enumerator.MoveNextAsync().AsTask());

        Assert.True(Assert.Single(source.CreatedStreams).Disposed);
        Assert.Equal(1, source.DisposedPipelines);
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task BrokenOrTruncatedPipelineBodiesAreNotPublished()
    {
        using var directory = new TestDirectory();
        using var source = new TestClient { FailBodyReads = true };
        using var cache = new SegmentCacheNntpClient(source, directory.Path, 1024);

        await Assert.ThrowsAsync<IOException>(() => ReadPipelineAsync(cache, ["a"]));
        Assert.True(Assert.Single(source.CreatedStreams).Disposed);
        source.FailBodyReads = false;
        source.DeclaredExtraBytes = 1;
        Assert.Equal(["a"], await ReadPipelineAsync(cache, ["a"]));
        source.DeclaredExtraBytes = 0;
        Assert.Equal(["a"], await ReadPipelineAsync(cache, ["a"]));
        Assert.Equal(3, source.PipelineBatches.Count);
        Assert.Equal(["a"], await ReadPipelineAsync(cache, ["a"]));
        Assert.Equal(3, source.PipelineBatches.Count);
    }

    [Fact]
    public async Task FailedEvictionsRetainAccountedEntriesAndRetryWhenDeletionRecovers()
    {
        using var directory = new TestDirectory();
        using var source = new TestClient();
        var allowDeletion = false;
        var attemptedDeletes = new List<string>();
        using var cache = new SegmentCacheNntpClient(source, directory.Path, PayloadFor("a").Length, path =>
        {
            attemptedDeletes.Add(path);
            if (!allowDeletion) return false;
            File.Delete(path);
            return true;
        });
        await ReadCachedAsync(cache, "a");
        await ReadCachedAsync(cache, "b");
        await ReadCachedAsync(cache, "a");
        await ReadCachedAsync(cache, "b");
        Assert.Equal(2, source.BodyCalls);

        allowDeletion = true;
        await ReadCachedAsync(cache, "c");

        Assert.True(attemptedDeletes.Count(path => Path.GetFileName(path) == Hash("a")) >= 2);
        Assert.True(attemptedDeletes.Count(path => Path.GetFileName(path) == Hash("b")) >= 2);
        await ReadCachedAsync(cache, "a");
        Assert.Equal(4, source.BodyCalls);
    }

    private static async Task<string[]> ReadPipelineAsync(SegmentCacheNntpClient cache, string[] ids)
    {
        var resultIds = new List<string>();
        await foreach (var result in cache.DecodedBodiesPipelinedAsync(ids, 8, CancellationToken.None))
        {
            Assert.True(result.Found);
            Assert.NotNull(result.Stream);
            Assert.Equal(PayloadFor(result.SegmentId), await ReadBodyAsync(result.Stream));
            resultIds.Add(result.SegmentId);
        }
        return resultIds.ToArray();
    }

    private static async Task<byte[]> ReadCachedAsync(SegmentCacheNntpClient cache, string id = "article")
    {
        var response = await cache.DecodedBodyAsync(id, CancellationToken.None);
        return await ReadBodyAsync(response.Stream);
    }

    private static async Task<byte[]> ReadBodyAsync(YencStream body)
    {
        await using var stream = body;
        using var contents = new MemoryStream();
        await stream.CopyToAsync(contents);
        return contents.ToArray();
    }

    private static byte[] PayloadFor(string id) => id == "article" ? Payload : Encoding.UTF8.GetBytes($"decoded:{id}");

    private static string Hash(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    private sealed class TestDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("nzbdav-segment-cache-test-");
        public string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }

    private sealed class TestClient : BaseNntpClient
    {
        public int BodyCalls { get; private set; }
        public List<string[]> PipelineBatches { get; } = [];
        public List<TrackedYencStream> CreatedStreams { get; } = [];
        public int DisposedPipelines { get; private set; }
        public string? MissingSegment { get; init; }
        public Action? BeforeHeaders { get; init; }
        public bool FailBodyReads { get; set; }
        public int DeclaredExtraBytes { get; set; }

        public override async IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
            IReadOnlyList<string> segmentIds, int depth, [EnumeratorCancellation] CancellationToken ct)
        {
            PipelineBatches.Add(segmentIds.ToArray());
            try
            {
                foreach (var id in segmentIds)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Yield();
                    yield return new PipelinedBodyResult
                    {
                        SegmentId = id,
                        Found = id != MissingSegment,
                        Stream = id == MissingSegment ? null : CreateStream(id),
                    };
                }
            }
            finally
            {
                DisposedPipelines++;
            }
        }

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken ct)
        {
            BodyCalls++;
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
            return Task.FromResult(new UsenetDecodedBodyResponse
            {
                SegmentId = segmentId,
                ResponseCode = (int)UsenetResponseType.ArticleRetrievedBodyFollows,
                ResponseMessage = "222 body follows",
                Stream = CreateStream(segmentId),
            });
        }

        private TrackedYencStream CreateStream(string id)
        {
            var stream = new TrackedYencStream(PayloadFor(id), BeforeHeaders, FailBodyReads, DeclaredExtraBytes);
            CreatedStreams.Add(stream);
            return stream;
        }
    }

    private sealed class TrackedYencStream(byte[] payload, Action? beforeHeaders, bool failReads, int declaredExtraBytes)
        : CachedYencStream(new UsenetYencHeader
        {
            FileName = "test.bin",
            FileSize = payload.Length + declaredExtraBytes,
            PartSize = payload.Length + declaredExtraBytes,
            LineLength = 128,
            PartNumber = 1,
            TotalParts = 1,
            PartOffset = 0,
        }, new MemoryStream(payload))
    {
        public bool Disposed { get; private set; }

        public override ValueTask<UsenetYencHeader?> GetYencHeadersAsync(CancellationToken cancellationToken = default)
        {
            beforeHeaders?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return base.GetYencHeadersAsync(cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (failReads) throw new IOException("Synthetic BODY failure");
            return base.ReadAsync(buffer, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed = true;
            base.Dispose(disposing);
        }
    }
}
