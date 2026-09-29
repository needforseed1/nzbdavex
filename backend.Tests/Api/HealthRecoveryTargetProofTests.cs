using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.SabControllers;
using NzbWebDAV.Api.SabControllers.HealthRecoveryTarget;
using NzbWebDAV.Clients.RadarrSonarr;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Tests.Api;

public class HealthRecoveryTargetProofTests
{
    private const string ApiKey = "private-davex-api-key-for-proof-test";
    private static readonly JsonElement Candidate = JsonSerializer.SerializeToElement(new
    {
        fields = new object[] { new { name = "host", value = "candidate.test" },
            new { name = "port", value = 8080 }, new { name = "urlBase", value = "/davex" } }
    });

    [Theory]
    [InlineData("Queued", true)]
    [InlineData("Searching", true)]
    [InlineData("Deleting", false)]
    [InlineData("Monitoring", false)]
    [InlineData("Replaced", false)]
    [InlineData("Failed", false)]
    [InlineData(null, false)]
    public async Task DiscoveryExchangesProofWithoutDisclosingApiKeyAndRequiresActiveRun(string? state, bool expected)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var runId = Guid.NewGuid();
        db.HealthRecoveries.Add(new HealthRecovery { DavItemId = Guid.NewGuid(), RunId = state is null ? Guid.NewGuid() : runId,
            State = state ?? "Searching" });
        await db.SaveChangesAsync();
        var requests = 0;
        using var transport = new HttpClient(new Handler(async request =>
        {
            requests++;
            Assert.Equal("/davex/api", request.RequestUri!.AbsolutePath);
            Assert.False(request.Headers.Contains("x-api-key"));
            Assert.DoesNotContain(ApiKey, request.RequestUri.ToString());
            Assert.DoesNotContain(ApiKey, request.Headers.ToString());
            var context = Context(request);
            Assert.False(context.Request.Query.ContainsKey("apikey"));
            var result = Assert.IsType<OkObjectResult>(await new HealthRecoveryTargetController(context,
                new DavDatabaseClient(db), Config()).HandleRequest());
            var json = JsonSerializer.SerializeToElement(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (!expected) Assert.Equal(JsonValueKind.Null, json.GetProperty("proof").ValueKind);
            return JsonResponse(json);
        }));
        var client = new HealthRecoveryArrClient("http://arr.test", "separate-arr-secret", "Sonarr", transport);

        Assert.Equal(expected, await client.IsDownloadTargetAsync(Candidate, ApiKey, runId, default));
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData("echo")]
    [InlineData("request-proof")]
    [InlineData("wrong-key")]
    [InlineData("wrong-run")]
    public async Task CandidateCannotAuthenticateByEchoingDiscoveryOrUsingAnotherKeyOrRun(string attack)
    {
        var runId = Guid.NewGuid();
        using var transport = new HttpClient(new Handler(request =>
        {
            var context = Context(request);
            var challenge = context.Request.Query["challenge"].ToString();
            var proof = attack switch
            {
                "request-proof" => context.Request.Headers[HealthRecoveryTargetProof.RequestHeader].ToString(),
                "wrong-key" => HealthRecoveryTargetProof.Response("another-server-key", runId, challenge),
                "wrong-run" => HealthRecoveryTargetProof.Response(ApiKey, Guid.NewGuid(), challenge),
                _ => null,
            };
            return Task.FromResult(JsonResponse(new { status = true, runId = runId.ToString(), proof }));
        }));
        var client = new HealthRecoveryArrClient("http://arr.test", "arr-key", "Sonarr", transport);
        Assert.False(await client.IsDownloadTargetAsync(Candidate, ApiKey, runId, default));
    }

    [Fact]
    public async Task PreviousSuccessfulResponseCannotAuthenticateANewChallenge()
    {
        var runId = Guid.NewGuid();
        string? oldChallenge = null;
        string? oldProof = null;
        using var transport = new HttpClient(new Handler(request =>
        {
            var challenge = Context(request).Request.Query["challenge"].ToString();
            if (oldChallenge is null)
            {
                oldChallenge = challenge;
                oldProof = HealthRecoveryTargetProof.Response(ApiKey, runId, challenge);
            }
            else Assert.NotEqual(oldChallenge, challenge);
            return Task.FromResult(JsonResponse(new { status = true, runId = runId.ToString(), proof = oldProof }));
        }));
        var client = new HealthRecoveryArrClient("http://arr.test", "arr-key", "Sonarr", transport);
        Assert.True(await client.IsDownloadTargetAsync(Candidate, ApiKey, runId, default));
        Assert.False(await client.IsDownloadTargetAsync(Candidate, ApiKey, runId, default));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("wrong-key")]
    [InlineData("tampered-run")]
    [InlineData("tampered-challenge")]
    [InlineData("response-proof")]
    [InlineData("missing-challenge")]
    [InlineData("malformed-challenge")]
    public async Task InvalidRequestProofIsRejectedBeforeDatabaseAccess(string attack)
    {
        var runId = Guid.NewGuid();
        var challenge = HealthRecoveryTargetProof.NewChallenge();
        var proof = HealthRecoveryTargetProof.Request(ApiKey, runId, challenge);
        switch (attack)
        {
            case "missing": proof = ""; break;
            case "malformed": proof = new string('z', 64); break;
            case "wrong-key": proof = HealthRecoveryTargetProof.Request("wrong-key", runId, challenge); break;
            case "tampered-run": runId = Guid.NewGuid(); break;
            case "tampered-challenge": challenge = HealthRecoveryTargetProof.NewChallenge(); break;
            case "response-proof": proof = HealthRecoveryTargetProof.Response(ApiKey, runId, challenge); break;
            case "missing-challenge": challenge = ""; break;
            case "malformed-challenge": challenge = "invalid"; break;
        }
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString($"?runId={runId}&challenge={challenge}");
        context.Request.Headers[HealthRecoveryTargetProof.RequestHeader] = proof;
        // No database is supplied: failed authentication must not reach it.
        var controller = new HealthRecoveryTargetController(context, null!, Config());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => controller.HandleRequest());
    }

    [Fact]
    public async Task ScopedProofCannotAuthorizeGeneralSabModes()
    {
        var runId = Guid.NewGuid();
        var challenge = HealthRecoveryTargetProof.NewChallenge();
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString($"?mode=get_config&runId={runId}&challenge={challenge}");
        context.Request.Headers[HealthRecoveryTargetProof.RequestHeader] = HealthRecoveryTargetProof.Request(ApiKey, runId, challenge);
        var controller = new SabApiController(null!, Config(), null!, null!, null!, null!, null!, null!)
            { ControllerContext = new ControllerContext { HttpContext = context } };
        Assert.IsType<UnauthorizedObjectResult>(await controller.HandleApiRequests());
    }

    private static ConfigManager Config()
    {
        var config = new ConfigManager();
        config.UpdateValues([new() { ConfigName = "api.key", ConfigValue = ApiKey }]);
        return config;
    }

    private static DefaultHttpContext Context(HttpRequestMessage request)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString(request.RequestUri!.Query);
        foreach (var header in request.Headers) context.Request.Headers[header.Key] = header.Value.ToArray();
        return context;
    }

    private static HttpResponseMessage JsonResponse(object value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value)) };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => handle(request);
    }
}
