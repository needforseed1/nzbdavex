using Microsoft.AspNetCore.Http;
using NzbWebDAV.Api.Controllers.GetWebdavItem;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models;
using NWebDav.Server;
using NWebDav.Server.Stores;
using NWebDav.Server.Props;
using NzbWebDAV.Services;
using NzbWebDAV.WebDav.Base;
using NzbWebDAV.WebDav.Requests;
using NzbWebDAV.Middlewares;

namespace NzbWebDAV.Tests.Api;

public class WebdavRangeTests
{
    [Theory]
    [InlineData("GET", "bytes=-3", 206, "bytes 7-9/10", 7, 3)]
    [InlineData("GET", "bytes=-99", 206, "bytes 0-9/10", 0, 10)]
    [InlineData("GET", "bytes=invalid", 200, "", 0, 10)]
    [InlineData("GET", "bytes=2-99", 206, "bytes 2-9/10", 2, 8)]
    [InlineData("GET", "bytes=10-", 416, "bytes */10", 0, 0)]
    [InlineData("GET", "bytes=-0", 416, "bytes */10", 0, 0)]
    [InlineData("HEAD", "bytes=2-4", 200, "", 0, 10)]
    public async Task WebdavMountUsesTheSameRangeSemanticsAsViewLinks(
        string method, string range, int status, string contentRange, int start, int count)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost");
        context.Request.Path = "/test";
        context.Request.Headers.Range = range;
        using var output = new MemoryStream();
        context.Response.Body = output;
        var handler = new GetAndHeadHandlerPatch(new TestStore(), new ProviderUsageTracker(),
            new ActiveReadRegistry(), new ConfigManager(), new PlaybackSessionStats());

        Assert.True(await handler.HandleRequestAsync(context));

        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(contentRange, context.Response.Headers.ContentRange.ToString());
        Assert.Equal(count, context.Response.ContentLength);
        Assert.Equal(method == "HEAD" ? [] : Enumerable.Range(start, count).Select(i => (byte)i).ToArray(), output.ToArray());
    }

    [Theory]
    [InlineData("GET", "bytes=2-4", 206, "bytes 2-4/10", 2, 3)]
    [InlineData("GET", "bytes=2-99", 206, "bytes 2-9/10", 2, 8)]
    [InlineData("GET", "bytes=2-9223372036854775807", 206, "bytes 2-9/10", 2, 8)]
    [InlineData("GET", "bytes=2-", 206, "bytes 2-9/10", 2, 8)]
    [InlineData("GET", "bytes=-3", 206, "bytes 7-9/10", 7, 3)]
    [InlineData("GET", "bytes=-99", 206, "bytes 0-9/10", 0, 10)]
    [InlineData("GET", "bytes=10-", 416, "bytes */10", 0, 0)]
    [InlineData("GET", "bytes=-0", 416, "bytes */10", 0, 0)]
    [InlineData("GET", "bytes=invalid", 200, "", 0, 10)]
    [InlineData("GET", "bytes=7-2", 200, "", 0, 10)]
    [InlineData("GET", "bytes=0-1,5-6", 200, "", 0, 10)]
    [InlineData("GET", "bytes=99999999999999999999999999-", 200, "", 0, 10)]
    [InlineData("HEAD", "bytes=2-4", 200, "", 0, 10)]
    public async Task RangeResponsesMatchTheBytesTheyAdvertise(
        string method, string range, int status, string contentRange, int start, int count)
    {
        var context = Context(method, range);
        var request = new GetWebdavItemRequest(context);
        var source = new MemoryStream(Enumerable.Range(0, 10).Select(i => (byte)i).ToArray());
        using var output = new MemoryStream();

        await using (var response = GetWebdavItemController.ApplyRange(request, source, context))
        {
            Assert.Equal(status, context.Response.StatusCode);
            Assert.Equal(contentRange, context.Response.Headers.ContentRange.ToString());
            Assert.Equal(count, context.Response.ContentLength);
            if (method != "HEAD") await response.CopyToAsync(output);
        }

        Assert.False(source.CanRead);
        Assert.Equal(method == "HEAD" ? [] : Enumerable.Range(start, count).Select(i => (byte)i).ToArray(), output.ToArray());
    }

    [Theory]
    [InlineData("bytes=0-", 416)]
    [InlineData("bytes=-5", 200)]
    public async Task EmptyFilesNeverProduceANegativeContentLength(string range, int status)
    {
        var context = Context("GET", range);
        await using var response = GetWebdavItemController.ApplyRange(
            new GetWebdavItemRequest(context), new MemoryStream(), context);

        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(0, context.Response.ContentLength);
        Assert.Equal(0, await response.ReadAsync(new byte[1]));
    }

    [Theory]
    [InlineData("etag", true)]
    [InlineData("date", true)]
    [InlineData("stale", false)]
    [InlineData("weak", false)]
    public async Task IfRangeOnlyServesPartialContentWhenTheValidatorMatches(string validator, bool matches)
    {
        var context = MountContext();
        var handler = new GetAndHeadHandlerPatch(new TestStore(), new ProviderUsageTracker(),
            new ActiveReadRegistry(), new ConfigManager(), new PlaybackSessionStats());
        await handler.HandleRequestAsync(context);
        var etag = context.Response.Headers.ETag.ToString();
        var modified = context.Response.Headers.LastModified.ToString();
        context = MountContext();
        context.Request.Headers.Range = "bytes=7-";
        context.Request.Headers.IfRange = validator switch
        {
            "etag" => etag,
            "date" => modified,
            "weak" => "W/" + etag,
            _ => "\"stale\""
        };
        using var output = new MemoryStream();
        context.Response.Body = output;

        await handler.HandleRequestAsync(context);

        Assert.Equal(matches ? 206 : 200, context.Response.StatusCode);
        Assert.Equal(matches ? new byte[] { 7, 8, 9 } : Enumerable.Range(0, 10).Select(i => (byte)i).ToArray(), output.ToArray());
    }

    [Fact]
    public async Task NotModifiedTakesPrecedenceOverAnUnsatisfiableRange()
    {
        var context = MountContext();
        var handler = new GetAndHeadHandlerPatch(new TestStore(), new ProviderUsageTracker(),
            new ActiveReadRegistry(), new ConfigManager(), new PlaybackSessionStats());
        await handler.HandleRequestAsync(context);
        var etag = context.Response.Headers.ETag;
        context = MountContext();
        context.Request.Headers.Range = "bytes=99-";
        context.Request.Headers.IfNoneMatch = etag;
        using var output = new MemoryStream();
        context.Response.Body = output;

        await handler.HandleRequestAsync(context);

        Assert.Equal(304, context.Response.StatusCode);
        Assert.Empty(output.ToArray());
        Assert.False(context.Response.Headers.ContainsKey("Content-Range"));
    }

    [Fact]
    public async Task MalformedRangeDoesNotPreventReportingAPlaybackFailure()
    {
        var context = MountContext();
        context.Request.Headers.Range = "bytes=invalid";
        context.Items["DavItem"] = new DavItem();
        var middleware = new ExceptionMiddleware(_ => throw new IOException("Playback failed"));

        await middleware.InvokeAsync(context);

        Assert.Equal(500, context.Response.StatusCode);
    }

    private static DefaultHttpContext MountContext()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost");
        context.Request.Path = "/test";
        return context;
    }

    private static DefaultHttpContext Context(string method, string range)
    {
        const string path = ".ids/test";
        const string key = "test-strm-key";
        var config = new ConfigManager();
        config.UpdateValues([new ConfigItem { ConfigName = "api.strm-key", ConfigValue = key }]);
        var context = new DefaultHttpContext();
        context.Items["configManager"] = config;
        context.Request.Method = method;
        context.Request.Path = $"/view/{path}";
        context.Request.QueryString = QueryString.Create("downloadKey", GetWebdavItemRequest.GenerateDownloadKey(key, path));
        context.Request.Headers.Range = range;
        return context;
    }

    private sealed class TestStore : IStore
    {
        public Task<IStoreItem?> GetItemAsync(Uri uri, CancellationToken cancellationToken) =>
            Task.FromResult<IStoreItem?>(new TestFile());
        public Task<IStoreCollection?> GetCollectionAsync(Uri uri, CancellationToken cancellationToken) =>
            Task.FromResult<IStoreCollection?>(null);
    }

    private sealed class TestFile : BaseStoreItem, IStoreItem
    {
        IPropertyManager IStoreItem.PropertyManager => new PropertyManager<TestFile>([
            new DavGetEtag<TestFile> { Getter = _ => "\"test-etag\"" },
            new DavGetLastModified<TestFile> { Getter = file => file.CreatedAt }
        ]);
        public override string Name => "test";
        public override string UniqueKey => "test-key";
        public override long FileSize => 10;
        public override DateTime CreatedAt => new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public override Task<Stream> GetReadableStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new MemoryStream(Enumerable.Range(0, 10).Select(i => (byte)i).ToArray()));
        protected override Task<DavStatusCode> UploadFromStreamAsync(UploadFromStreamRequest request) => throw new NotSupportedException();
        protected override Task<StoreItemResult> CopyAsync(CopyRequest request) => throw new NotSupportedException();
    }
}
