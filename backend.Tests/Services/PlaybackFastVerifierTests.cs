using System.Text;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Services;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Services;

public class PlaybackFastVerifierTests
{
    [Theory]
    [InlineData("stat")]
    [InlineData("body")]
    public async Task ConfirmedMissingArticleExceptionRejectsTheCandidate(string mode)
    {
        var client = new VerificationClient((id, _) => throw new UsenetArticleNotFoundException(id));

        Assert.Equal(PlaybackFastVerifier.Verdict.Dead, await Verify(client, mode, "missing"));
    }

    [Fact]
    public async Task PartialSampleAvailabilityRemainsUnverified()
    {
        var client = new VerificationClient((id, _) => id == "available"
            ? Task.FromResult(Found()) : throw new TimeoutException());

        Assert.Equal(PlaybackFastVerifier.Verdict.Timeout, await Verify(client, "stat", "available", "timeout"));
    }

    [Fact]
    public async Task MissingSampleOverridesAvailabilityAndTimeouts()
    {
        var client = new VerificationClient((id, _) => id switch
        {
            "available" => Task.FromResult(Found()),
            "missing" => throw new UsenetArticleNotFoundException(id),
            _ => throw new TimeoutException(),
        });

        Assert.Equal(PlaybackFastVerifier.Verdict.Dead,
            await Verify(client, "stat", "available", "missing", "timeout"));
    }

    [Fact]
    public async Task MissingErrorForAnotherArticleIsNotEvidenceForTheSample()
    {
        var client = new VerificationClient((_, _) => throw new UsenetArticleNotFoundException("another-article"));

        Assert.Equal(PlaybackFastVerifier.Verdict.Timeout, await Verify(client, "stat", "sample"));
    }

    [Fact]
    public async Task EverySampleMustBeAvailableForVerifiedResult()
    {
        var client = new VerificationClient((_, _) => Task.FromResult(Found()));

        Assert.Equal(PlaybackFastVerifier.Verdict.Available, await Verify(client, "stat", "first", "last"));
    }

    [Fact]
    public async Task ConfirmedMissingSampleCancelsSlowSiblingsWithoutWaitingForTheirTimeout()
    {
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new VerificationClient(async (id, ct) =>
        {
            if (id == "missing")
            {
                await slowStarted.Task.WaitAsync(ct);
                throw new UsenetArticleNotFoundException(id);
            }
            slowStarted.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { if (ct.IsCancellationRequested) slowCancelled.TrySetResult(); }
            return Found();
        });

        var verdict = await Verify(client, "stat", "missing", "slow").WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(PlaybackFastVerifier.Verdict.Dead, verdict);
        await slowCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task<PlaybackFastVerifier.Verdict> Verify(
        INntpClient client, string mode, params string[] articles)
    {
        var xml = "<nzb><file subject='movie.mkv'><segments>" + string.Join("",
            articles.Select(id => $"<segment bytes='100'>{id}</segment>")) + "</segments></file></nzb>";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        return (await new PlaybackFastVerifier(client).VerifyAsync(stream, mode, articles.Length, default)).Verdict;
    }

    private static UsenetStatResponse Found() => new()
    {
        ResponseCode = 223, ResponseMessage = "223 Article exists", ArticleExists = true,
    };

    private sealed class VerificationClient(Func<string, CancellationToken, Task<UsenetStatResponse>> check)
        : WrappingNntpClient(null!)
    {
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken cancellationToken) =>
            check(segmentId, cancellationToken);

        public override async Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, CancellationToken cancellationToken)
        {
            await check(segmentId, cancellationToken);
            throw new NotSupportedException();
        }
    }
}
