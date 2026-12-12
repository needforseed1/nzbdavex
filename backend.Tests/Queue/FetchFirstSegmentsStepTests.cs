using System.Collections.Concurrent;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Queue.DeobfuscationSteps._1.FetchFirstSegment;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Tests.Queue;

public class FetchFirstSegmentsStepTests
{
    [Theory]
    [InlineData(286, 150, 64)]
    [InlineData(40, 150, 40)]
    [InlineData(286, 32, 37)]
    public void FirstSegmentConcurrencyAvoidsConfiguredCapacityStampede(
        int files,
        int configuredConnections,
        int expected)
    {
        Assert.Equal(
            expected,
            FetchFirstSegmentsStep.ResolveConcurrency(files, configuredConnections));
    }

    [Fact]
    public async Task TransientProviderFailureIsNotRetriedDuringPreparation()
    {
        var files = Enumerable.Range(0, 5).Select(NzbFile).ToList();
        var client = new FlakyFirstSegmentClient(
            failuresBySegment: new() { ["file-3-segment"] = 1 });

        var error = await Assert.ThrowsAsync<RetryableDownloadException>(() =>
            FetchFirstSegmentsStep.FetchFirstSegments(
                files, client, new ConfigManager(), CancellationToken.None));

        Assert.Equal(1, client.Attempts["file-3-segment"]);
        Assert.Contains("after one provider pass", error.Message);
    }

    [Fact]
    public async Task PersistentProviderFailureRemainsDescribedAsUnverified()
    {
        var files = new List<NzbFile> { NzbFile(0) };
        var client = new FlakyFirstSegmentClient(
            failuresBySegment: new() { ["file-0-segment"] = int.MaxValue });

        var error = await Assert.ThrowsAsync<RetryableDownloadException>(() =>
            FetchFirstSegmentsStep.FetchFirstSegments(
                files, client, new ConfigManager(), CancellationToken.None));

        Assert.Equal(1, client.Attempts["file-0-segment"]);
        Assert.True(error.IsRetryableDownloadException());
        Assert.False(error.IsNonRetryableDownloadException());
        Assert.IsType<CouldNotConnectToUsenetException>(error.InnerException);
        Assert.Contains("Preparation could not verify", error.Message);
        Assert.Contains("file-0-segment", error.Message);
        Assert.Contains("file-0", error.Message);
        Assert.Contains("after one provider pass", error.Message);
        Assert.Contains("provider checks returned no result", error.Message);
        Assert.DoesNotContain("provider unavailable", error.Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CallerCancellationIsNotConvertedToPreparationFailure()
    {
        var files = new List<NzbFile> { NzbFile(0) };
        var client = new FlakyFirstSegmentClient(
            failuresBySegment: new() { ["file-0-segment"] = int.MaxValue });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FetchFirstSegmentsStep.FetchFirstSegments(
                files, client, new ConfigManager(), cancellation.Token));

        Assert.Equal(1, client.Attempts["file-0-segment"]);
    }

    [Fact]
    public async Task FirstSegmentPrepRunDeadlineBecomesAReportedFailure()
    {
        var files = new List<NzbFile> { NzbFile(0) };
        var client = new FlakyFirstSegmentClient(
            stalledSegments: ["file-0-segment"]);

        var error = await Assert.ThrowsAsync<RetryableDownloadException>(() =>
            FetchFirstSegmentsStep.FetchFirstSegments(
                files,
                client,
                new ConfigManager(),
                CancellationToken.None,
                TimeSpan.FromMilliseconds(50)));

        Assert.Equal(1, client.Attempts["file-0-segment"]);
        Assert.Contains("Preparation stopped after", error.Message);
        Assert.Contains("provider work did not finish in time", error.Message);
    }

    [Fact]
    public async Task MissingBasePar2DoesNotCancelMediaPreparation()
    {
        using var client = new FlakyFirstSegmentClient(missingSegments: ["movie.par2-segment"]);
        var files = await FetchFirstSegmentsStep.FetchFirstSegments(
            [NzbFile("movie.par2"), NzbFile("movie.mkv")], client, new ConfigManager(), CancellationToken.None);

        Assert.True(files[0].MissingFirstSegment);
        Assert.False(files[1].MissingFirstSegment);
        Assert.NotNull(files[1].First16KB);
    }

    [Fact]
    public async Task BasePar2ProviderFailureRemainsRetryable()
    {
        using var client = new FlakyFirstSegmentClient(failuresBySegment: new() { ["movie.par2-segment"] = 1 });
        await Assert.ThrowsAsync<RetryableDownloadException>(() =>
            FetchFirstSegmentsStep.FetchFirstSegments(
                [NzbFile("movie.par2")], client, new ConfigManager(), CancellationToken.None));
    }

    [Fact]
    public async Task ConfirmedMissingRequiredArticleFailsPreparationWithoutRetry()
    {
        var files = new List<NzbFile> { NzbFile(0) };
        var client = new FlakyFirstSegmentClient(
            missingSegments: ["file-0-segment"]);

        var error = await Assert.ThrowsAsync<NonRetryableDownloadException>(() =>
            FetchFirstSegmentsStep.FetchFirstSegments(
                files, client, new ConfigManager(), CancellationToken.None));

        Assert.Equal(1, client.Attempts["file-0-segment"]);
        Assert.Contains("missing from every available Usenet provider", error.Message);
    }

    [Fact]
    public async Task ConfirmedMissingRequiredArticleCancelsOtherPrepWork()
    {
        var files = Enumerable.Range(0, 3).Select(NzbFile).ToList();
        var client = new FlakyFirstSegmentClient(
            missingSegments: ["file-0-segment"],
            stalledSegments: ["file-1-segment", "file-2-segment"]);

        var error = await Assert.ThrowsAsync<NonRetryableDownloadException>(() =>
            FetchFirstSegmentsStep.FetchFirstSegments(
                    files, client, new ConfigManager(), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(1)));

        Assert.Contains("missing from every available Usenet provider", error.Message);
        Assert.Equal(1, client.Attempts["file-0-segment"]);
        Assert.Equal(1, client.Attempts["file-1-segment"]);
        Assert.Equal(1, client.Attempts["file-2-segment"]);
    }

    [Fact]
    public async Task PreparationSharesOneFallbackAdmissionContextAcrossFirstSegments()
    {
        var files = Enumerable.Range(0, 3).Select(NzbFile).ToList();
        var client = new FlakyFirstSegmentClient();

        await FetchFirstSegmentsStep.FetchFirstSegments(
            files, client, new ConfigManager(), CancellationToken.None);

        var contexts = client.FallbackContexts.ToArray();
        Assert.Equal(3, contexts.Length);
        Assert.DoesNotContain(contexts, context => context is null);
        Assert.Single(contexts.Distinct(ReferenceEqualityComparer.Instance));
    }

    [Fact]
    public void PrepSkipsDiscardedSidecarsSamplesAndRecoveryPar2Volumes()
    {
        var files = new[]
        {
            NzbFile("movie.part01.rar"),
            NzbFile("movie.nfo"),
            NzbFile("movie.sfv"),
            NzbFile("movie-sample.mkv"),
            NzbFile("movie.vol00+01.par2"),
        };

        var selected = FetchFirstSegmentsStep.SelectFilesForPrep(
            files,
            ["*.nfo", "*.sfv", "*sample.mkv", "*.par2"]);

        Assert.Equal("movie.part01.rar", Assert.Single(selected).GetSubjectFileName());
    }

    [Fact]
    public void PrepKeepsBasePar2IndexEvenWhenPar2FilesAreDiscarded()
    {
        var basePar2 = NzbFile("movie.par2");

        var selected = FetchFirstSegmentsStep.SelectFilesForPrep(
            [basePar2],
            ["*.par2"]);

        Assert.Same(basePar2, Assert.Single(selected));
    }

    private static NzbFile NzbFile(int index)
    {
        var file = new NzbFile { Subject = $"file-{index}" };
        file.Segments.Add(new NzbSegment
        {
            Bytes = 1,
            MessageId = $"file-{index}-segment",
        });
        return file;
    }

    private static NzbFile NzbFile(string fileName)
    {
        var file = new NzbFile { Subject = $"[1/1] - \"{fileName}\" yEnc" };
        file.Segments.Add(new NzbSegment
        {
            Bytes = 1,
            MessageId = $"{fileName}-segment",
        });
        return file;
    }

    private sealed class FlakyFirstSegmentClient(
        Dictionary<string, int>? failuresBySegment = null,
        IReadOnlyCollection<string>? missingSegments = null,
        IReadOnlyCollection<string>? stalledSegments = null) : NntpClient
    {
        private readonly ConcurrentDictionary<string, int> _remainingFailures =
            new(failuresBySegment ?? []);

        public ConcurrentDictionary<string, int> Attempts { get; } = new();
        public ConcurrentBag<PrepFallbackContext?> FallbackContexts { get; } = [];

        public override async Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
            SegmentId segmentId, CancellationToken cancellationToken)
        {
            var id = segmentId.ToString();
            Attempts.AddOrUpdate(id, 1, (_, previous) => previous + 1);
            FallbackContexts.Add(cancellationToken.GetContext<PrepFallbackContext>());
            cancellationToken.ThrowIfCancellationRequested();

            if (missingSegments?.Contains(id) == true)
                throw new UsenetArticleNotFoundException(id);

            if (stalledSegments?.Contains(id) == true)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            var shouldFail = false;
            _remainingFailures.AddOrUpdate(
                id,
                _ => 0,
                (_, remaining) =>
                {
                    shouldFail = remaining > 0;
                    return Math.Max(0, remaining - 1);
                });
            if (shouldFail)
                throw new CouldNotConnectToUsenetException(
                    "No Usenet provider could complete the operation.",
                    new TimeoutException("Provider did not become usable."));

            // A minimal valid yEnc body: bytes {1, 2, 3} encode to "+,-".
            var body = "=ybegin line=128 size=3 name=test\r\n+,-\r\n=yend size=3\r\n"u8.ToArray();
            return new UsenetDecodedArticleResponse
            {
                SegmentId = segmentId,
                ResponseCode = (int)UsenetResponseType.ArticleRetrievedHeadAndBodyFollow,
                ResponseMessage = "220 article follows",
                ArticleHeaders = new UsenetArticleHeader { Headers = new Dictionary<string, string>() },
                Stream = new YencStream(new MemoryStream(body)),
            };
        }

        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken cancellationToken)
            => DecodedArticleAsync(segmentId, cancellationToken);

        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override void Dispose()
        {
        }
    }
}
