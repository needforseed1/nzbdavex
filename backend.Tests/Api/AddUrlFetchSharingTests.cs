using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using NzbWebDAV.Api.SabControllers.AddUrl;
using NzbWebDAV.Config;

namespace NzbWebDAV.Tests.Api;

public class AddUrlFetchSharingTests
{
    [Fact]
    public async Task ConcurrentAddsShareOneDownloadThatOutlivesAnAbandonedRequest()
    {
        await using var server = SlowNzbServer.Start();
        var configManager = new ConfigManager();
        configManager.UpdateValues([new() { ConfigName = "api.key", ConfigValue = "test-key" }]);
        var fetches = new SabUrlFetchCoalescer(configManager);
        var url = $"{server.Prefix}api?t=get&id={Guid.NewGuid():N}";

        // A client (AIOStreams, for example) gives up while a cold indexer is
        // still generating the NZB, then retries the same URL.
        using var abandoned = new CancellationTokenSource();
        var first = AddUrlRequest.New(Context(url, abandoned.Token), configManager, null!, null!, fetches);
        await server.RequestReceived.WaitAsync(TimeSpan.FromSeconds(5));
        abandoned.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        var retry = AddUrlRequest.New(Context(url, CancellationToken.None), configManager, null!, null!, fetches);
        server.Release();
        var request = await retry.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, server.Requests);
        Assert.Equal("Release.Name.nzb", request.FileName);
        using var reader = new StreamReader(request.NzbFileStream);
        Assert.Equal(SlowNzbServer.Body, await reader.ReadToEndAsync());
    }

    private static HttpContext Context(string url, CancellationToken aborted)
    {
        var context = new DefaultHttpContext { RequestAborted = aborted };
        context.Request.QueryString = QueryString.Create(new Dictionary<string, string?>
        {
            ["mode"] = "addurl",
            ["name"] = url,
        });
        return context;
    }

    private sealed class SlowNzbServer : IAsyncDisposable
    {
        public const string Body = "<nzb></nzb>";
        private readonly HttpListener _listener = new();
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _loop;
        private int _requests;

        private SlowNzbServer()
        {
            var port = FreePort();
            Prefix = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(Prefix);
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        public string Prefix { get; }
        public int Requests => Volatile.Read(ref _requests);
        public Task RequestReceived => _received.Task;

        public static SlowNzbServer Start() => new();
        public void Release() => _release.TrySetResult();

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch
                {
                    return;
                }

                Interlocked.Increment(ref _requests);
                _received.TrySetResult();
                _ = Task.Run(async () =>
                {
                    await _release.Task;
                    var bytes = Encoding.UTF8.GetBytes(Body);
                    context.Response.ContentType = "application/x-nzb";
                    context.Response.AddHeader("Content-Disposition", "attachment; filename=\"Release.Name.nzb\"");
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                });
            }
        }

        private static int FreePort()
        {
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        public async ValueTask DisposeAsync()
        {
            _release.TrySetResult();
            _listener.Stop();
            _listener.Close();
            try { await _loop; } catch { /* listener shut down */ }
        }
    }
}
