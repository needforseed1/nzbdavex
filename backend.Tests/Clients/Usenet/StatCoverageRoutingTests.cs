using System.Runtime.CompilerServices;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Services;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class StatCoverageRoutingTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public void FirstTriesGoToWellCoveredAndUnmeasuredServersWithPeriodicExploration()
    {
        var tracker = new StatCoverageTracker();
        tracker.Record("easynews", 990, 10);
        tracker.Record("eweka", 985, 15);
        tracker.Record("farm", 30, 970);
        tracker.Record("barely-seen", 0, 100); // Below the sample minimum: still unmeasured.
        string[] servers = ["easynews", "eweka", "farm", "barely-seen"];

        var tiers = Enumerable.Range(0, StatCoverageTracker.ExploreEvery)
            .Select(_ => tracker.FirstTryTier(servers, x => x)).ToList();

        Assert.Equal(StatCoverageTracker.ExploreEvery - 1,
            tiers.Count(tier => tier.SequenceEqual(["easynews", "eweka", "barely-seen"])));
        Assert.Single(tiers, tier => tier.SequenceEqual(servers));
        Assert.Equal(0.97, tracker.MissRate("FARM")!.Value, 3);
    }

    [Fact]
    public void AFileOnlyOneServerCarriesIsRoutedThereWithoutReorderingOtherFiles()
    {
        var tracker = new StatCoverageTracker();
        tracker.Record("easynews", 100_000, 400);
        tracker.Record("eweka", 99_000, 1_400);
        string[] servers = ["easynews", "eweka"];
        using (StatCoverageTracker.BeginFile())
        {
            for (var i = 0; i < 1000; i++)
            {
                tracker.Record("easynews", 0, 32);
                tracker.Record("eweka", 32, 0);
            }
            Assert.Equal(["eweka"], tracker.FirstTryTier(servers, x => x));
            Assert.True(tracker.FallbackRank("eweka") < tracker.FallbackRank("easynews"));
        }

        // 32,000 misses on that file added only its cap to the shared rate.
        Assert.Equal((400.0 + StatCoverageTracker.FileContributionCap) / 100_900,
            tracker.MissRate("easynews")!.Value, 6);
        Assert.Equal(servers, tracker.FirstTryTier(servers, x => x));
    }

    [Fact]
    public async Task MeasuredPoorServerStopsTakingFirstTries()
    {
        var poor = new StatClient(StatAnswer.Missing);
        var good = new StatClient(StatAnswer.Found);
        using var client = CreateClient([Provider(poor, "poor"), Provider(good, "good")]);
        client.StatCoverage.Record("poor", 30, 970);
        client.StatCoverage.Record("good", 1000, 0);
        using var budget = new BackgroundHealthBudget(1).Enter();

        for (var i = 0; i < 10; i++)
            await client.CheckAllSegmentsPipelinedAsync([$"a{i}", $"b{i}"], depth: 2, fallbackConcurrency: 1,
                null, CancellationToken.None, qualifyProviders: false).WaitAsync(TestTimeout);

        Assert.Equal(10, good.Calls);
        Assert.True(poor.Calls <= 1, $"poor server took {poor.Calls} first tries");
    }

    [Fact]
    public async Task BusyServerCarryingTheFileIsWaitedForInsteadOfAskingServersThatLackIt()
    {
        var lacks = new StatClient(StatAnswer.Missing);
        var carries = new StatClient(StatAnswer.Found);
        var carryingPool = new ConnectionPool<INntpClient>(1, _ => ValueTask.FromResult<INntpClient>(carries));
        using var client = CreateClient([Provider(lacks, "lacks"), Provider(carryingPool, "carries")]);
        var busy = await carryingPool.GetConnectionLockAsync(SemaphorePriority.High, CancellationToken.None);
        using var budget = new BackgroundHealthBudget(1).Enter();
        using var file = StatCoverageTracker.BeginFile();
        client.StatCoverage.Record("lacks", 0, 100);
        client.StatCoverage.Record("carries", 100, 0);

        // Busy for longer than one provider attempt, shorter than the batch's operation time.
        var check = client.CheckAllSegmentsPipelinedAsync(["s1", "s2"], depth: 2, fallbackConcurrency: 1,
            null, CancellationToken.None, qualifyProviders: false);
        await Task.Delay(TimeSpan.FromMilliseconds(250));
        busy.Dispose();
        await check.WaitAsync(TestTimeout);

        Assert.Equal(1, carries.Calls);
        Assert.Equal(0, lacks.Calls);
    }

    [Fact]
    public async Task SecondAccountOnTheSameServerIsNotAskedAfterItSaidMissing()
    {
        var firstAccount = new StatClient(StatAnswer.Missing);
        var secondAccount = new StatClient(StatAnswer.Missing);
        var other = new StatClient(StatAnswer.Missing);
        using var client = CreateClient([
            Provider(firstAccount, "farm"), Provider(secondAccount, "farm"), Provider(other, "other")]);
        using var budget = new BackgroundHealthBudget(1).Enter();

        await Assert.ThrowsAsync<UsenetArticleNotFoundException>(() => client.CheckAllSegmentsPipelinedAsync(
            ["s1", "s2"], depth: 2, fallbackConcurrency: 1, null, CancellationToken.None,
            qualifyProviders: false).WaitAsync(TestTimeout));

        Assert.Equal(1, firstAccount.Calls + secondAccount.Calls);
        Assert.Equal(1, other.Calls);
    }

    private static MultiProviderNntpClient CreateClient(List<MultiConnectionNntpClient> providers) => new(
        providers,
        new ProviderUsageTracker(),
        providerAttemptTimeout: TimeSpan.FromMilliseconds(100),
        providerOperationTimeout: TimeSpan.FromMilliseconds(400),
        indeterminateRecoveryBudget: TimeSpan.FromMilliseconds(400),
        bulkStatProbeTimeout: TimeSpan.FromMilliseconds(75));

    private static MultiConnectionNntpClient Provider(INntpClient transport, string host) =>
        Provider(new ConnectionPool<INntpClient>(4, _ => ValueTask.FromResult(transport)), host);

    private static MultiConnectionNntpClient Provider(ConnectionPool<INntpClient> pool, string host) => new(
        pool,
        ProviderType.Pooled,
        new ProviderCircuitBreaker(host),
        host,
        byteLimit: null,
        bytesUsedOffset: 0,
        priority: 0,
        prepOnly: false,
        prepSpreadEnabled: true);

    private enum StatAnswer { Found, Missing }

    private sealed class StatClient(StatAnswer answer) : NntpClient
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public override async IAsyncEnumerable<PipelinedStatResult> StatsPipelinedAsync(
            IReadOnlyList<string> segmentIds, int depth,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            foreach (var segmentId in segmentIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return new PipelinedStatResult { SegmentId = segmentId, Exists = answer == StatAnswer.Found };
            }
        }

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
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId,
            Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId,
            Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override void Dispose() { }
    }
}
