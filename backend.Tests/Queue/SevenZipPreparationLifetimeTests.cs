using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Queue.FileProcessors;
using UsenetSharp.Models;
using FileInfo = NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos.GetFileInfosStep.FileInfo;

namespace NzbWebDAV.Tests.Queue;

public class SevenZipPreparationLifetimeTests
{
    [Fact]
    public async Task FailedSizeProbeCancelsAndDrainsOtherVolumesBeforePreparationReturns()
    {
        var config = new ConfigManager();
        config.UpdateValues([new ConfigItem
        {
            ConfigName = "usenet.providers",
            ConfigValue = """{"Providers":[{"Type":1,"Host":"news.example","Port":563,"UseSsl":true,"User":"test","Pass":"test","MaxConnections":2}]}""",
        }]);
        Assert.Equal(2, config.GetMaxQueueConnections());
        using var client = new SizeProbeClient();
        var files = Enumerable.Range(1, 4).Select(number => new FileInfo
        {
            FileName = $"archive.7z.{number:D3}",
            FileSize = null,
            ReleaseDate = DateTimeOffset.UnixEpoch,
            NzbFile = new NzbFile
            {
                Subject = number.ToString(),
                Segments = { new NzbSegment { MessageId = $"volume-{number}", Bytes = 100 } },
            },
        }).ToList();
        var processor = new SevenZipProcessor(files, client, config, null, CancellationToken.None);
        var preparation = processor.ProcessAsync(new InlineProgress<int>(_ => { }));

        try
        {
            await client.CleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(preparation.IsCompleted);
            Assert.False(client.CleanedUp);
            Assert.Equal(["1", "2"], client.RequestedVolumes);
        }
        finally
        {
            client.AllowCleanup.TrySetResult();
        }

        var error = await Assert.ThrowsAsync<IOException>(() => preparation.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(client.Failure, error);
        Assert.True(client.CleanedUp);
        Assert.Equal(["1", "2"], client.RequestedVolumes);
    }

    private sealed class SizeProbeClient : NntpClient
    {
        private readonly TaskCompletionSource _siblingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CleanupStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowCleanup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IOException Failure { get; } = new("Archive size probe failed");
        public List<string> RequestedVolumes { get; } = [];
        public bool CleanedUp { get; private set; }

        public override async Task<long> GetFileSizeAsync(NzbFile file, CancellationToken ct)
        {
            RequestedVolumes.Add(file.Subject);
            if (file.Subject == "1")
            {
                await _siblingStarted.Task;
                throw Failure;
            }

            _siblingStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
                return 100;
            }
            finally
            {
                CleanupStarted.TrySetResult();
                await AllowCleanup.Task;
                CleanedUp = true;
            }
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
