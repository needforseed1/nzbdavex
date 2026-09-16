using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Models;
using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class ProviderHealthPipelineDepthTests
{
    [Theory]
    [InlineData(null, 32)]
    [InlineData(8, 8)]
    public async Task BulkSchedulerHonorsLargerProviderDepthWithoutIncreasingItsPeerDepth(
        int? peerOverride, int expectedPeerDepth)
    {
        await using var deepServer = new GatedStatServer(64);
        await using var peerServer = new GatedStatServer(expectedPeerDepth);
        using var deep = Provider(deepServer, "deep", 64);
        using var peer = Provider(peerServer, "peer", peerOverride);
        using var client = new MultiProviderNntpClient([deep, peer], new ProviderUsageTracker());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await deep.PrewarmAsync(1, deadline.Token);
        await peer.PrewarmAsync(1, deadline.Token);
        var articles = Enumerable.Range(0, 512).Select(index => $"article-{index}").ToArray();

        var check = client.CheckAllSegmentsPipelinedAsync(
            articles, depth: 32, fallbackConcurrency: 2, null, deadline.Token, qualifyProviders: false);
        try
        {
            // Each server reads its full initial window before returning this
            // pending read. No server has sent an article response yet, so
            // these are actual outstanding commands, not configured arguments.
            var nextCommands = await Task.WhenAll(deepServer.FirstWindow, peerServer.FirstWindow)
                .WaitAsync(deadline.Token);
            var extraCommand = Task.WhenAny(nextCommands);
            await Task.WhenAny(extraCommand, Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token));
            Assert.All(nextCommands, next => Assert.False(next.IsCompleted,
                "A provider sent more commands than its depth before receiving any response."));
            Assert.Equal(64, deepServer.Requests.Count);
            Assert.Equal(expectedPeerDepth, peerServer.Requests.Count);

            deepServer.ReleaseResponses();
            peerServer.ReleaseResponses();
            await check;

            var requested = deepServer.Requests.Concat(peerServer.Requests).ToArray();
            Assert.Equal(articles.Length, requested.Length);
            Assert.Equal(articles.Order(), requested.Order());
        }
        finally
        {
            deepServer.ReleaseResponses();
            peerServer.ReleaseResponses();
            await deadline.CancelAsync();
            try { await check; }
            catch (Exception) when (deadline.IsCancellationRequested) { }
        }
    }

    private static MultiConnectionNntpClient Provider(GatedStatServer server, string name, int? depth) => new(
        new ConnectionPool<INntpClient>(1, async token =>
        {
            var client = new BaseNntpClient();
            try
            {
                await client.ConnectAsync("127.0.0.1", server.Port, false, token);
                await client.AuthenticateAsync("user", "pass", token);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }), ProviderType.Pooled, new ProviderCircuitBreaker(name), name,
        byteLimit: null, bytesUsedOffset: 0, priority: 0, prepOnly: false, prepSpreadEnabled: true,
        healthPipeliningDepth: depth);

    private sealed class GatedStatServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _lifetime = new(TimeSpan.FromSeconds(15));
        private readonly TaskCompletionSource<Task<string?>> _firstWindow =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _server;
        public int Port { get; }
        public ConcurrentQueue<string> Requests { get; } = new();
        public Task<Task<string?>> FirstWindow => _firstWindow.Task;

        public GatedStatServer(int expectedDepth)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _server = RunAsync(expectedDepth);
        }

        public void ReleaseResponses() => _release.TrySetResult();

        private async Task RunAsync(int expectedDepth)
        {
            try
            {
                using var socket = await _listener.AcceptTcpClientAsync(_lifetime.Token);
                await using var stream = socket.GetStream();
                using var reader = new StreamReader(stream, Encoding.Latin1, leaveOpen: true);
                await using var writer = new StreamWriter(stream, Encoding.Latin1, leaveOpen: true)
                {
                    AutoFlush = true,
                };
                await writer.WriteLineAsync("200 ready");
                Assert.StartsWith("AUTHINFO USER", await reader.ReadLineAsync(_lifetime.Token));
                await writer.WriteLineAsync("281 authenticated");
                var firstIds = new List<string>(expectedDepth);
                for (var index = 0; index < expectedDepth; index++)
                    firstIds.Add(Record(await reader.ReadLineAsync(_lifetime.Token)));

                var nextCommand = reader.ReadLineAsync(_lifetime.Token).AsTask();
                _firstWindow.TrySetResult(nextCommand);
                await _release.Task.WaitAsync(_lifetime.Token);
                foreach (var id in firstIds)
                    await writer.WriteLineAsync($"223 0 <{id}>");

                while (await nextCommand is { } command)
                {
                    var id = Record(command);
                    await writer.WriteLineAsync($"223 0 <{id}>");
                    nextCommand = reader.ReadLineAsync(_lifetime.Token).AsTask();
                }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                _firstWindow.TrySetCanceled(_lifetime.Token);
            }
            catch (Exception error)
            {
                _firstWindow.TrySetException(error);
                throw;
            }
        }

        private string Record(string? command)
        {
            Assert.NotNull(command);
            Assert.StartsWith("STAT <", command);
            Assert.EndsWith(">", command);
            var id = command[6..^1];
            Requests.Enqueue(id);
            return id;
        }

        public async ValueTask DisposeAsync()
        {
            await _lifetime.CancelAsync();
            _listener.Stop();
            await _server;
            _lifetime.Dispose();
        }
    }
}
