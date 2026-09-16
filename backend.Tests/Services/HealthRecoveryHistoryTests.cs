using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using NzbWebDAV.Clients.RadarrSonarr;
using static NzbWebDAV.Clients.RadarrSonarr.HealthRecoveryArrClient;

namespace NzbWebDAV.Tests.Services;

public class HealthRecoveryHistoryTests
{
    private static readonly Target Episodes = new(9, 7, "/tv/Show/12-13.mkv", "Original",
        [112, 113], [12, 13], 1, JsonSerializer.SerializeToElement(new { }),
        JsonSerializer.SerializeToElement(new { }));

    [Fact]
    public async Task MultiEpisodeHistoryUsesSeriesAndIncludesBothEpisodesAcrossOverlappingPages()
    {
        using var handler = new HistoryHandler((page, request) =>
        {
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            Assert.Equal("9", query["seriesIds"].ToString());
            Assert.False(query.ContainsKey("episodeId"));
            Assert.False(query.ContainsKey("downloadId"));
            // New history arriving between reads shifts the page boundary by one.
            return page == 1
                ? Page(1501, Enumerable.Range(501, 1000).Reverse(), 112)
                : Page(1501, Enumerable.Range(1, 501).Reverse(), 113);
        });
        using var http = new HttpClient(handler);
        var client = new HealthRecoveryArrClient("http://arr.test", "test", "Sonarr", http);

        var history = await client.HistoryAsync(Episodes, null, default);

        Assert.Equal([1, 2], handler.Pages);
        Assert.Equal(1500, history.Length);
        Assert.Equal(1500, history.Select(r => r.GetProperty("id").GetInt32()).Distinct().Count());
        Assert.Contains(history, r => r.GetProperty("episodeId").GetInt32() == 112);
        Assert.Contains(history, r => r.GetProperty("episodeId").GetInt32() == 113);
        Assert.Contains(history, r => r.GetProperty("id").GetInt32() == 1);
    }

    [Theory]
    [InlineData(2000)]
    [InlineData(3000)]
    public async Task RepeatedFullPageFailsInsteadOfReturningIncompleteHistory(int totalRecords)
    {
        using var handler = new HistoryHandler((_, _) => Page(totalRecords, Enumerable.Range(1, 1000), 112));
        using var http = new HttpClient(handler);
        var client = new HealthRecoveryArrClient("http://arr.test", "test", "Sonarr", http);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.HistoryAsync(Episodes, null, default));

        Assert.Contains("could not be read completely", error.Message);
        Assert.Equal([1, 2], handler.Pages);
    }

    [Fact]
    public async Task SpecificDownloadRetainsItsFilterOnEveryPage()
    {
        const string download = "replacement + second/attempt";
        using var handler = new HistoryHandler((page, request) =>
        {
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            Assert.Equal(download, query["downloadId"].ToString());
            Assert.False(query.ContainsKey("seriesIds"));
            return page == 1 ? Page(1001, Enumerable.Range(2, 1000), 112) : Page(1001, [1], 113);
        });
        using var http = new HttpClient(handler);
        var client = new HealthRecoveryArrClient("http://arr.test", "test", "Sonarr", http);

        Assert.Equal(1001, (await client.HistoryAsync(Episodes, download, default)).Length);
        Assert.Equal([1, 2], handler.Pages);
    }

    [Theory]
    [InlineData(19500, 1, 500)]
    [InlineData(19001, 1, 999)]
    [InlineData(18500, 2, 1500)]
    public async Task MonitoringStopsAtSubmissionBaselineWithoutReadingOlderHistory(
        int baseline, int expectedPages, int expectedRecords)
    {
        using var handler = new HistoryHandler((page, _) =>
            Page(20000, Enumerable.Range(20001 - page * 1000, 1000).Reverse(), 112));
        using var http = new HttpClient(handler);
        var client = new HealthRecoveryArrClient("http://arr.test", "test", "Sonarr", http);

        var history = await client.HistoryAsync(Episodes, null, default, afterId: baseline);

        Assert.Equal(expectedPages, handler.Pages.Count);
        Assert.Equal(expectedRecords, history.Length);
        Assert.All(history, record => Assert.True(record.GetProperty("id").GetInt32() > baseline));
        Assert.Contains(history, record => record.GetProperty("id").GetInt32() == baseline + 1);
    }

    private static string Page(int total, IEnumerable<int> ids, int episodeId) =>
        JsonSerializer.Serialize(new { totalRecords = total, records = ids.Select(id => new { id, episodeId, eventType = "downloadFolderImported" }) });

    private sealed class HistoryHandler(Func<int, HttpRequestMessage, string> response) : HttpMessageHandler
    {
        public List<int> Pages { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/api/v3/history", request.RequestUri!.AbsolutePath);
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            Assert.Equal("1000", query["pageSize"].ToString());
            Assert.Equal("id", query["sortKey"].ToString());
            Assert.Equal("descending", query["sortDirection"].ToString());
            var page = int.Parse(query["page"].ToString());
            Pages.Add(page);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response(page, request), System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
}
